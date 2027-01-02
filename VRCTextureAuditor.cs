// VRCTextureAuditor.cs  v1.5.1
// Nautilus-II
// プロジェクト内（Assets配下）のテクスチャを走査し、メモリ使用量と設定の問題候補を一覧化するEditor拡張。
// 使い方: Assets/Editor フォルダに入れて、メニュー Tools > Nautilus-II > Texture Auditor
// Unity 2022.3 / C# 9 想定。VRChat SDKへの直接依存はない。
//
// できること:
//  - Assets配下のTexture2Dを走査し、解像度・推定メモリ・圧縮形式・ミップマップ有無・
//    Read/Write有効・sRGB設定・最大サイズ設定（maxTextureSize）を集計
//  - 問題候補の検出（2048超 / 非圧縮 / Read/Write有効 / ミップマップ無し / 2の累乗でない /
//    法線マップらしい名前なのにNormal Map設定でない疑い / 最大サイズ設定の不整合）
//  - メモリ大きい順Top 30・問題リスト（どちらもクリックで選択）、絞り込み検索
//  - レポートコピー、全件CSV保存
//  - 自動更新（マニフェスト照合 + SHA256検証 + 自己置換 + ロールバック）
//
// ※「問題」は確認候補であり断定ではありません。UI用途など意図的な設定の場合があります。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Profiling;

public class VRCTextureAuditor : EditorWindow
{
    public const string ToolVersion = "1.5.1";

    private const string ManifestUrlKey = "VRCTextureAuditor.ManifestUrl";
    private const string DefaultManifestUrl = "https://raw.githubusercontent.com/saitoshunske-droid/vrc-world-load-checker/main/manifest-texture.json";
    private const string AutoApplyKey = "VRCTextureAuditor.AutoApply";
    private const string LastCheckKey = "VRCTextureAuditor.LastCheckUtc";

    // 問題リストの表示上限（件数が多いプロジェクトでUIが重くならないようにする）
    private const int MaxIssuesToShow = 500;

    [Serializable]
    private class UpdateManifest
    {
        public string version;
        public string url;
        public string sha256;
        public string notes;
    }

    private class TextureInfo
    {
        public Texture2D Texture;
        public string Path;
        public string Name;
        public int Width;
        public int Height;
        public long Bytes;
        public TextureFormat Format;
        public bool HasMipmap;
        public bool IsReadable;
        public bool HasImporter;
        public bool SRGB;
        public int MaxTextureSize;
        public TextureImporterType TextureType;
        public bool StreamingMipmaps;
        public int AnisoLevel;
        public FilterMode FilterMode;
        public TextureWrapMode WrapMode;
        public bool AlphaIsTransparency;
        public bool CrunchedCompression;
        public TextureImporterAlphaSource AlphaSource;
        public bool AndroidOverridden;
        public int AndroidMaxTextureSize;
        public TextureImporterFormat AndroidFormat;
        public List<string> Issues = new List<string>();
    }

    private class IssueEntry
    {
        public string Category;
        public string Label;
        public Texture2D Target;
        public long Bytes;
    }

    private Vector2 _scroll;
    private string _filter = "";
    private string _report = "";
    private string _scanStatus = "";
    private bool _showTop = true;
    private bool _showIssues = true;
    private bool _hasScanned;
    private long _totalBytes;

    private readonly List<TextureInfo> _textures = new List<TextureInfo>();
    private readonly List<TextureInfo> _topTextures = new List<TextureInfo>();
    private readonly List<IssueEntry> _issues = new List<IssueEntry>();

    private string _updateStatus = "";
    private int _updateRetryCount;
    private bool _updateInProgress;

    [MenuItem("Tools/Nautilus-II/Texture Auditor")]
    public static void Open()
    {
        GetWindow<VRCTextureAuditor>("Texture Auditor");
    }

    private void OnEnable()
    {
        // 起動時の自動チェック（24時間に1回まで、マニフェストURL設定時のみ）
        string url = EditorPrefs.GetString(ManifestUrlKey, DefaultManifestUrl);
        if (string.IsNullOrEmpty(url)) return;
        long last = 0;
        long.TryParse(EditorPrefs.GetString(LastCheckKey, "0"), out last);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (now - last < 24 * 3600) return;
        EditorPrefs.SetString(LastCheckKey, now.ToString());
        CheckForUpdate(true);
    }

    private bool MatchesFilter(string label)
    {
        if (string.IsNullOrEmpty(_filter)) return true;
        return label.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private void OnGUI()
    {
        EditorGUILayout.LabelField("NautilusⅡ Texture Auditor  v" + ToolVersion, EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(
            "Assets配下のテクスチャを走査し、推定メモリの大きい順と設定の問題候補を一覧化します。" +
            "推定メモリは実行時メモリの推定値です。「問題」は確認候補で、UI用途など意図的な設定の場合があります。",
            MessageType.Info);

        if (GUILayout.Button("テクスチャを走査", GUILayout.Height(28)))
        {
            Scan();
        }

        EditorGUILayout.BeginHorizontal();
        GUI.enabled = !string.IsNullOrEmpty(_report);
        if (GUILayout.Button("レポートをコピー"))
        {
            EditorGUIUtility.systemCopyBuffer = _report;
        }
        GUI.enabled = !string.IsNullOrEmpty(_report);
        if (GUILayout.Button("レポートをファイル保存"))
        {
            ExportReport();
        }
        GUI.enabled = _textures.Count > 0;
        if (GUILayout.Button("全件をCSV保存"))
        {
            ExportCsv();
        }
        GUI.enabled = true;
        EditorGUILayout.EndHorizontal();

        _filter = EditorGUILayout.TextField("一覧の絞り込み", _filter);

        if (!string.IsNullOrEmpty(_scanStatus))
        {
            EditorGUILayout.HelpBox(_scanStatus, MessageType.Info);
        }

        _scroll = EditorGUILayout.BeginScrollView(_scroll);

        if (!string.IsNullOrEmpty(_report))
        {
            EditorGUILayout.TextArea(_report);
        }

        if (_topTextures.Count > 0)
        {
            EditorGUILayout.Space();
            _showTop = EditorGUILayout.Foldout(_showTop,
                "推定メモリの大きいテクスチャ Top 30（クリックで選択）", true);
            if (_showTop)
            {
                int topMatched = 0;
                foreach (TextureInfo info in _topTextures)
                {
                    if (info.Texture == null) continue;
                    // パスだけでなく圧縮形式名（ASTC、DXT等）でも絞り込めるようにする
                    if (!MatchesFilter(info.Path) &&
                        !MatchesFilter(info.Format.ToString()) &&
                        !MatchesFilter(info.TextureType.ToString())) continue;
                    topMatched++;
                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.LabelField(FormatBytes(info.Bytes), GUILayout.Width(90));
                    EditorGUILayout.LabelField(info.Width + "x" + info.Height, GUILayout.Width(90));
                    EditorGUILayout.LabelField(info.Format.ToString(), GUILayout.Width(120));
                    if (GUILayout.Button(info.Path, EditorStyles.linkLabel))
                    {
                        Selection.activeObject = info.Texture;
                        EditorGUIUtility.PingObject(info.Texture);
                    }
                    EditorGUILayout.EndHorizontal();
                }
                if (!string.IsNullOrEmpty(_filter) && topMatched == 0)
                {
                    EditorGUILayout.LabelField("絞り込みに一致するTop項目はありません。");
                }
            }
        }

        if (_hasScanned)
        {
            EditorGUILayout.Space();
            _showIssues = EditorGUILayout.Foldout(_showIssues,
                "問題候補 " + _issues.Count + " 件（クリックで選択）", true);
            if (_showIssues)
            {
                if (_issues.Count == 0)
                {
                    EditorGUILayout.LabelField("問題候補は見つかりませんでした。");
                }
                int matched = 0;
                int shown = 0;
                foreach (IssueEntry entry in _issues)
                {
                    if (!MatchesFilter(entry.Label)) continue;
                    matched++;
                    if (shown >= MaxIssuesToShow) continue;
                    shown++;
                    if (GUILayout.Button(entry.Label, EditorStyles.linkLabel) && entry.Target != null)
                    {
                        Selection.activeObject = entry.Target;
                        EditorGUIUtility.PingObject(entry.Target);
                    }
                }
                if (matched > shown)
                {
                    EditorGUILayout.LabelField(
                        "表示は先頭 " + shown + " 件のみです（該当 " + matched +
                        " 件）。絞り込み検索かCSV保存で全件を確認してください。");
                }
            }
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("自動更新", EditorStyles.boldLabel);
        string manifestUrl = EditorPrefs.GetString(ManifestUrlKey, DefaultManifestUrl);
        string editedUrl = EditorGUILayout.TextField("マニフェストURL", manifestUrl);
        if (editedUrl != manifestUrl) EditorPrefs.SetString(ManifestUrlKey, editedUrl);
        bool autoApply = EditorPrefs.GetBool(AutoApplyKey, true);
        bool editedAuto = EditorGUILayout.Toggle("見つけたら自動で適用", autoApply);
        if (editedAuto != autoApply) EditorPrefs.SetBool(AutoApplyKey, editedAuto);
        if (GUILayout.Button("更新を確認"))
        {
            CheckForUpdate(false);
        }
        if (GUILayout.Button("前バージョンに戻す (.bak.txt)"))
        {
            Rollback();
        }
        if (!string.IsNullOrEmpty(_updateStatus))
        {
            EditorGUILayout.HelpBox(_updateStatus, MessageType.Info);
        }

        EditorGUILayout.EndScrollView();
    }

    private void Scan()
    {
        _textures.Clear();
        _topTextures.Clear();
        _issues.Clear();
        _totalBytes = 0;
        _report = "";

        // プロジェクト内（Assets配下）だけを対象にする
        string[] guids = AssetDatabase.FindAssets("t:Texture2D");
        List<string> paths = new List<string>();
        foreach (string guid in guids)
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) continue;
            if (!path.StartsWith("Assets/")) continue;
            paths.Add(path);
        }

        bool cancelled = false;
        int errorCount = 0;
        try
        {
            for (int i = 0; i < paths.Count; i++)
            {
                // 進捗表示とキャンセル受付（毎件だと重いので数件ごとに更新）
                if (i % 8 == 0 || i == paths.Count - 1)
                {
                    float progress = paths.Count == 0 ? 1f : (float)i / paths.Count;
                    bool cancelRequested = EditorUtility.DisplayCancelableProgressBar(
                        "テクスチャ走査中",
                        (i + 1) + " / " + paths.Count + "  " + paths[i],
                        progress);
                    if (cancelRequested)
                    {
                        cancelled = true;
                        break;
                    }
                }

                try
                {
                    TextureInfo info = InspectTexture(paths[i]);
                    if (info == null) continue;
                    DetectIssues(info);
                    _textures.Add(info);
                    _totalBytes += info.Bytes;
                }
                catch (Exception)
                {
                    errorCount++;
                }
            }
        }
        finally
        {
            EditorUtility.ClearProgressBar();
        }

        // メモリ大きい順に並べ替え、Top 30を確定
        _textures.Sort(delegate (TextureInfo a, TextureInfo b)
        {
            return b.Bytes.CompareTo(a.Bytes);
        });
        for (int i = 0; i < _textures.Count && i < 30; i++)
        {
            _topTextures.Add(_textures[i]);
        }

        // 問題リストもメモリの大きいテクスチャのものから先に表示する
        _issues.Sort(delegate (IssueEntry a, IssueEntry b)
        {
            return b.Bytes.CompareTo(a.Bytes);
        });

        _hasScanned = true;
        _report = BuildReport(paths.Count, cancelled, errorCount);

        if (cancelled)
        {
            _scanStatus = "走査をキャンセルしました。途中までの結果（" + _textures.Count +
                " 件）を表示しています。";
        }
        else
        {
            _scanStatus = "走査完了: テクスチャ " + _textures.Count + " 件 / 推定メモリ合計 " +
                FormatBytes(_totalBytes) + " / 問題候補 " + _issues.Count + " 件";
            if (errorCount > 0)
            {
                _scanStatus += "（読み込みエラー " + errorCount + " 件）";
            }
        }
        Repaint();
    }

    private TextureInfo InspectTexture(string path)
    {
        Texture2D tex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        if (tex == null) return null;

        TextureImporter importer = AssetImporter.GetAtPath(path) as TextureImporter;

        TextureInfo info = new TextureInfo();
        info.Texture = tex;
        info.Path = path;
        info.Name = tex.name;
        info.Width = tex.width;
        info.Height = tex.height;
        info.Bytes = Profiler.GetRuntimeMemorySizeLong(tex);
        info.Format = tex.format;
        info.HasMipmap = tex.mipmapCount > 1;
        info.HasImporter = importer != null;
        if (importer != null)
        {
            info.IsReadable = tex.isReadable || importer.isReadable;
            info.SRGB = importer.sRGBTexture;
            info.MaxTextureSize = importer.maxTextureSize;
            info.TextureType = importer.textureType;
            info.StreamingMipmaps = importer.streamingMipmaps;
            info.AnisoLevel = importer.anisoLevel;
            info.FilterMode = importer.filterMode;
            info.WrapMode = importer.wrapMode;
            info.AlphaIsTransparency = importer.alphaIsTransparency;
            info.CrunchedCompression = importer.crunchedCompression;
            info.AlphaSource = importer.alphaSource;
            TextureImporterPlatformSettings android =
                importer.GetPlatformTextureSettings("Android");
            if (android != null && android.overridden)
            {
                info.AndroidOverridden = true;
                info.AndroidMaxTextureSize = android.maxTextureSize;
                info.AndroidFormat = android.format;
            }
            if (!importer.mipmapEnabled) info.HasMipmap = false;
        }
        else
        {
            info.IsReadable = tex.isReadable;
            info.SRGB = false;
            info.MaxTextureSize = 0;
            info.TextureType = TextureImporterType.Default;
            info.FilterMode = FilterMode.Bilinear;
            info.WrapMode = TextureWrapMode.Clamp;
            info.AlphaIsTransparency = false;
            info.CrunchedCompression = false;
            info.AlphaSource = TextureImporterAlphaSource.FromInput;
        }
        return info;
    }

    private void DetectIssues(TextureInfo info)
    {
        int maxDim = Math.Max(info.Width, info.Height);
        // maxTextureSizeで縮小される分は実効サイズで判定する（2048超の誤検出削減）
        int effectiveMaxDim = (info.HasImporter && info.MaxTextureSize > 0)
            ? Math.Min(maxDim, info.MaxTextureSize) : maxDim;

        if (effectiveMaxDim > 2048)
        {
            AddIssue(info, "2048超",
                "最大辺が2048pxを超えています (" + info.Width + "x" + info.Height +
                ")。VRChat向けでは縮小を検討してください");
        }

        // 小さいテクスチャの非圧縮は影響が小さいので、実効最大辺256px以上を対象にする
        // （maxTextureSizeで縮小される分は実効サイズで判定し、誤検出を減らす）
        if (effectiveMaxDim >= 256 && IsUncompressedFormat(info.Format))
        {
            AddIssue(info, "非圧縮",
                "圧縮されていない形式です (" + info.Format +
                ")。圧縮形式にするとメモリを大きく減らせる可能性があります");
        }

        // 小さいテクスチャはRead/Writeの二重保持でも影響が小さいので、実効最大辺256px以上を対象にする
        if (info.IsReadable && effectiveMaxDim >= 256)
        {
            AddIssue(info, "Read/Write有効",
                "Read/Writeが有効です。CPU側にもコピーが保持され、メモリ使用量が増えます" +
                "（スクリプトから読み書きしないなら無効化を検討してください）");
        }

        // 小さいテクスチャはミップマップ無しでも影響が小さいので、最大辺128px以上を対象にする。
        // Sprite / GUI / Cursor / Cookie はミップマップ無し・非2の累乗が通常の設定なので対象外（誤検出削減）
        bool isUiLike = info.HasImporter &&
            (info.TextureType == TextureImporterType.Sprite ||
             info.TextureType == TextureImporterType.GUI ||
             info.TextureType == TextureImporterType.Cursor ||
             info.TextureType == TextureImporterType.Cookie);
        if (!info.HasMipmap && maxDim >= 128 && !isUiLike)
        {
            AddIssue(info, "ミップマップ無し",
                "ミップマップがありません。遠距離でちらつきや描画帯域の増加につながる場合があります" +
                "（UI用途では意図的な場合があります）");
        }

        if (!isUiLike && maxDim >= 128 &&
            (!IsPowerOfTwo(info.Width) || !IsPowerOfTwo(info.Height)))
        {
            AddIssue(info, "2の累乗でない",
                "解像度が2の累乗ではありません (" + info.Width + "x" + info.Height +
                ")。圧縮やミップマップの制約を受ける場合があります");
        }

        // Repeatラッピングは2の累乗でないと一部プラットフォームでClampに落ちる場合がある
        if (info.HasImporter && !isUiLike && info.WrapMode == TextureWrapMode.Repeat &&
            (!IsPowerOfTwo(info.Width) || !IsPowerOfTwo(info.Height)))
        {
            AddIssue(info, "Repeatなのに2の累乗でない",
                "Wrap ModeがRepeatですが解像度が2の累乗ではありません (" +
                info.Width + "x" + info.Height +
                ")。一部プラットフォームで繰り返しが効かなくなる場合があります");
        }

        if (info.HasImporter && LooksLikeNormalMap(info.Name) &&
            info.TextureType != TextureImporterType.NormalMap)
        {
            AddIssue(info, "法線マップ設定の疑い",
                "名前に法線マップらしい語が含まれますが、Texture Type が Normal Map ではありません。" +
                "法線マップでなければ問題ありません（要確認）");
        }

        if (info.HasImporter)
        {
            if (info.MaxTextureSize > 0 && info.MaxTextureSize < maxDim)
            {
                AddIssue(info, "最大サイズ不整合",
                    "maxTextureSize (" + info.MaxTextureSize +
                    ") が実解像度の最大辺 (" + maxDim +
                    ") より小さいです。プラットフォーム別の上書き設定などを確認してください");
            }
            else if (info.MaxTextureSize > maxDim && info.MaxTextureSize > 2048)
            {
                // 既定の2048上限が実解像度より大きいだけの場合は通常の状態なので対象にしない
                AddIssue(info, "最大サイズ不整合",
                    "実解像度の最大辺 (" + maxDim + ") より大きい上限 maxTextureSize (" +
                    info.MaxTextureSize + ") が設定されています。" +
                    "上限を下げても見た目は変わらない可能性があります（要確認）");
            }

            // Quest/Android向けの上書きが大きい・非圧縮だと、PCでは問題なくてもQuestで重くなる
            if (info.AndroidOverridden && info.AndroidMaxTextureSize > 2048)
            {
                AddIssue(info, "Android上書きが大きい",
                    "Android向け上書きのmaxTextureSize (" + info.AndroidMaxTextureSize +
                    ") が2048を超えています。Quest向けでは縮小を検討してください");
            }
            int androidEffectiveMaxDim = (info.AndroidOverridden && info.AndroidMaxTextureSize > 0)
                ? Math.Min(maxDim, info.AndroidMaxTextureSize) : maxDim;
            if (info.AndroidOverridden && androidEffectiveMaxDim >= 256 &&
                IsUncompressedImporterFormat(info.AndroidFormat))
            {
                AddIssue(info, "Android上書きが非圧縮",
                    "Android向け上書きの形式が非圧縮です (" + info.AndroidFormat +
                    ")。ASTC等の圧縮形式を検討してください");
            }

            // 大きいテクスチャはStreaming Mipmapsで必要なミップだけ読み込むとメモリを抑えられる
            if (info.HasMipmap && effectiveMaxDim >= 1024 && !info.StreamingMipmaps && !isUiLike)
            {
                AddIssue(info, "Streaming Mipmaps無効",
                    "1024px以上でミップマップがありますがStreaming Mipmapsが無効です。" +
                    "有効化すると遠距離でのメモリ使用量を抑えられる場合があります（要確認）");
            }

            // Filter ModeがPointなら異方性フィルタリングは効かないので対象外
            if (info.AnisoLevel >= 8 && effectiveMaxDim >= 512 && !isUiLike &&
                info.FilterMode != FilterMode.Point)
            {
                AddIssue(info, "Anisoが高い",
                    "異方性フィルタリング (Aniso Level " + info.AnisoLevel +
                    ") が高めです。床・地面など斜めに見る面以外では下げても見た目が変わりにくい場合があります");
            }

            if (info.SRGB &&
                (info.TextureType == TextureImporterType.NormalMap ||
                 info.TextureType == TextureImporterType.SingleChannel ||
                 info.TextureType == TextureImporterType.Lightmap ||
                 info.TextureType == TextureImporterType.DirectionalLightmap ||
                 info.TextureType == TextureImporterType.Shadowmask))
            {
                AddIssue(info, "sRGB設定の疑い",
                    "Texture Typeが " + info.TextureType +
                    " ですがsRGBが有効です。データ系テクスチャでは通常sRGBは無効にします（要確認）");
            }

            // Trilinearはミップマップ間の補間なので、ミップが無いと効果が無い
            if (!info.HasMipmap && info.FilterMode == FilterMode.Trilinear && !isUiLike)
            {
                AddIssue(info, "Trilinearなのにミップマップ無し",
                    "Filter ModeがTrilinearですがミップマップがありません。" +
                    "ミップマップを有効化するか、Bilinearへの変更を検討してください（要確認）");
            }

            // Android上書きが本体の上限より大きいと、Quest側だけ重くなる
            if (info.AndroidOverridden && info.MaxTextureSize > 0 &&
                info.AndroidMaxTextureSize > info.MaxTextureSize)
            {
                AddIssue(info, "Android上書きが本体より大きい",
                    "Android向け上書きのmaxTextureSize (" + info.AndroidMaxTextureSize +
                    ") が本体のmaxTextureSize (" + info.MaxTextureSize +
                    ") より大きいです。Quest向けでは本体以下を検討してください");
            }

            if (info.TextureType == TextureImporterType.Sprite &&
                !info.AlphaIsTransparency && HasAlphaFormat(info.Format))
            {
                AddIssue(info, "Alpha is Transparency無効",
                    "Spriteでアルファを持つ形式 (" + info.Format +
                    ") ですがAlpha is Transparencyが無効です。" +
                    "透明部分の縁に色がにじむ場合があります（要確認）");
            }

            // Crunch圧縮はダウンロードサイズを減らす代わりにロード時の展開コストと品質劣化がある
            if (info.CrunchedCompression)
            {
                AddIssue(info, "Crunch圧縮",
                    "Crunch圧縮が有効です。ロード時間の増加や画質劣化の可能性があるため、" +
                    "意図した設定か確認してください（要確認）");
            }

            // アルファを使わないのにアルファ付き形式だと、その分メモリを余分に使う疑い
            if (info.AlphaSource == TextureImporterAlphaSource.None &&
                effectiveMaxDim >= 256 && HasAlphaFormat(info.Format))
            {
                AddIssue(info, "アルファ未使用の疑い",
                    "Alpha SourceがNoneですがアルファを持つ形式 (" + info.Format +
                    ") です。アルファが不要ならRGB系の圧縮形式でメモリを減らせる場合があります（要確認）");
            }
        }
    }

    private void AddIssue(TextureInfo info, string category, string message)
    {
        info.Issues.Add("[" + category + "] " + message);
        IssueEntry entry = new IssueEntry();
        entry.Category = category;
        entry.Label = "[" + category + "] " + info.Path + " - " + message;
        entry.Target = info.Texture;
        entry.Bytes = info.Bytes;
        _issues.Add(entry);
    }

    private static bool HasAlphaFormat(TextureFormat format)
    {
        string name = format.ToString();
        return name.IndexOf("RGBA", StringComparison.Ordinal) >= 0 ||
            name.IndexOf("ARGB", StringComparison.Ordinal) >= 0 ||
            name.IndexOf("BGRA", StringComparison.Ordinal) >= 0 ||
            name.IndexOf("DXT5", StringComparison.Ordinal) >= 0 ||
            name.IndexOf("BC7", StringComparison.Ordinal) >= 0 ||
            name.IndexOf("ASTC", StringComparison.Ordinal) >= 0;
    }

    private static bool IsPowerOfTwo(int value)
    {
        return value > 0 && (value & (value - 1)) == 0;
    }

    private static bool IsUncompressedFormat(TextureFormat format)
    {
        switch (format)
        {
            case TextureFormat.Alpha8:
            case TextureFormat.R8:
            case TextureFormat.R16:
            case TextureFormat.RG16:
            case TextureFormat.RGB24:
            case TextureFormat.RGBA32:
            case TextureFormat.ARGB32:
            case TextureFormat.BGRA32:
            case TextureFormat.RGB565:
            case TextureFormat.ARGB4444:
            case TextureFormat.RGBA4444:
            case TextureFormat.RHalf:
            case TextureFormat.RGHalf:
            case TextureFormat.RGBAHalf:
            case TextureFormat.RFloat:
            case TextureFormat.RGFloat:
            case TextureFormat.RGBAFloat:
                return true;
            default:
                return false;
        }
    }

    private static bool IsUncompressedImporterFormat(TextureImporterFormat format)
    {
        switch (format)
        {
            case TextureImporterFormat.RGBA32:
            case TextureImporterFormat.BGRA32:
            case TextureImporterFormat.RGB24:
            case TextureImporterFormat.Alpha8:
            case TextureImporterFormat.R16:
            case TextureImporterFormat.RGBAHalf:
            case TextureImporterFormat.RGBAFloat:
                return true;
            default:
                return false;
        }
    }

    // 名前からの推測にすぎないため、断定せず「疑い」として扱う
    private static bool LooksLikeNormalMap(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        string lower = name.ToLowerInvariant();
        if (lower.Contains("normal")) return true;
        string[] tokens = lower.Split(new char[] { '_', '-', ' ', '.' });
        foreach (string token in tokens)
        {
            if (token == "n" || token == "nrm" || token == "bump") return true;
        }
        return false;
    }

    private string BuildReport(int targetCount, bool cancelled, int errorCount)
    {
        int issueTextureCount = 0;
        int readableCount = 0;
        int mipmapCount = 0;
        int srgbCount = 0;
        int noImporterCount = 0;
        int androidOverrideCount = 0;
        int streamingCount = 0;
        int highAnisoCount = 0;
        int crunchCount = 0;
        Dictionary<string, int> formatCounts = new Dictionary<string, int>();
        Dictionary<string, int> typeCounts = new Dictionary<string, int>();
        foreach (TextureInfo info in _textures)
        {
            if (info.Issues.Count > 0) issueTextureCount++;
            if (info.IsReadable) readableCount++;
            if (info.HasMipmap) mipmapCount++;
            if (info.HasImporter && info.SRGB) srgbCount++;
            if (!info.HasImporter) noImporterCount++;
            if (info.AndroidOverridden) androidOverrideCount++;
            if (info.HasImporter && info.StreamingMipmaps) streamingCount++;
            if (info.HasImporter && info.AnisoLevel >= 8) highAnisoCount++;
            if (info.HasImporter && info.CrunchedCompression) crunchCount++;
            string formatName = info.Format.ToString();
            int count;
            if (!formatCounts.TryGetValue(formatName, out count)) count = 0;
            formatCounts[formatName] = count + 1;
            string typeName = info.HasImporter ? info.TextureType.ToString() : "(インポーターなし)";
            int typeCount;
            if (!typeCounts.TryGetValue(typeName, out typeCount)) typeCount = 0;
            typeCounts[typeName] = typeCount + 1;
        }

        Dictionary<string, int> categoryCounts = new Dictionary<string, int>();
        foreach (IssueEntry entry in _issues)
        {
            int count;
            if (!categoryCounts.TryGetValue(entry.Category, out count)) count = 0;
            categoryCounts[entry.Category] = count + 1;
        }

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("[要約] NautilusⅡ Texture Auditor v" + ToolVersion +
            " / " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        sb.AppendLine("テクスチャ総数 " + _textures.Count + " 件 / 推定メモリ合計 " +
            FormatBytes(_totalBytes) + " / 問題候補 " + _issues.Count +
            " 件（対象テクスチャ " + issueTextureCount + " 枚）");
        if (cancelled)
        {
            sb.AppendLine("※走査はキャンセルされました。対象 " + targetCount +
                " 件のうち途中までの結果です。");
        }
        if (errorCount > 0)
        {
            sb.AppendLine("※読み込みエラー " + errorCount + " 件を除いています。");
        }
        sb.AppendLine();
        sb.AppendLine("[内訳]");
        sb.AppendLine("Read/Write有効: " + readableCount + " 件 / ミップマップ有り: " +
            mipmapCount + " 件 / ミップマップ無し: " + (_textures.Count - mipmapCount) +
            " 件 / sRGB有効: " + srgbCount + " 件");
        sb.AppendLine("Android向け上書き設定あり: " + androidOverrideCount + " 件 / Streaming Mipmaps有効: " +
            streamingCount + " 件 / Aniso 8以上: " + highAnisoCount + " 件 / Crunch圧縮: " +
            crunchCount + " 件");
        if (noImporterCount > 0)
        {
            sb.AppendLine("インポーターを取得できなかったもの: " + noImporterCount +
                " 件（sRGB・最大サイズ等は未確認）");
        }
        sb.AppendLine();
        sb.AppendLine("[問題候補の内訳]");
        if (categoryCounts.Count == 0)
        {
            sb.AppendLine("なし");
        }
        else
        {
            List<string> categories = new List<string>(categoryCounts.Keys);
            categories.Sort(StringComparer.Ordinal);
            foreach (string category in categories)
            {
                sb.AppendLine(category + ": " + categoryCounts[category] + " 件");
            }
        }
        sb.AppendLine();
        sb.AppendLine("[圧縮形式の内訳]");
        List<string> formats = new List<string>(formatCounts.Keys);
        formats.Sort(delegate (string a, string b)
        {
            return formatCounts[b].CompareTo(formatCounts[a]);
        });
        foreach (string formatName in formats)
        {
            sb.AppendLine(formatName + ": " + formatCounts[formatName] + " 件");
        }
        sb.AppendLine();
        sb.AppendLine("[Texture Typeの内訳]");
        List<string> typeNames = new List<string>(typeCounts.Keys);
        typeNames.Sort(delegate (string a, string b)
        {
            return typeCounts[b].CompareTo(typeCounts[a]);
        });
        foreach (string typeName in typeNames)
        {
            sb.AppendLine(typeName + ": " + typeCounts[typeName] + " 件");
        }
        sb.AppendLine();
        sb.AppendLine("[推定メモリの大きい順 Top 30]");
        for (int i = 0; i < _topTextures.Count; i++)
        {
            TextureInfo info = _topTextures[i];
            sb.AppendLine((i + 1) + ". " + FormatBytes(info.Bytes) + "  " +
                info.Width + "x" + info.Height + "  " + info.Format + "  " + info.Path);
        }
        sb.AppendLine();
        sb.AppendLine("[注記]");
        sb.AppendLine("推定メモリは Profiler.GetRuntimeMemorySizeLong による推定値です。" +
            "問題候補は確認のための目安で、意図的な設定の場合があります。");
        return sb.ToString();
    }

    private void ExportReport()
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string path = EditorUtility.SaveFilePanel(
            "レポートを保存", "", "texture-audit-report-" + stamp + ".txt", "txt");
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            File.WriteAllText(path, _report, new UTF8Encoding(true));
            _scanStatus = "レポートを保存しました: " + path;
        }
        catch (Exception e)
        {
            _scanStatus = "レポート保存に失敗: " + e.Message;
        }
        Repaint();
    }

    private void ExportCsv()
    {
        string path = EditorUtility.SaveFilePanel(
            "テクスチャ一覧をCSV保存", "",
            "texture-audit-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv", "csv");
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("path,name,width,height,estimatedBytes,estimatedMB,format," +
                "hasMipmap,readWrite,sRGB,maxTextureSize,textureType,streamingMipmaps,anisoLevel,filterMode,wrapMode,alphaIsTransparency,crunchedCompression,alphaSource,androidOverridden,androidMaxTextureSize,androidFormat,effectiveMaxSize,issueCount,issues");
            foreach (TextureInfo info in _textures)
            {
                double megaBytes = info.Bytes / (1024.0 * 1024.0);
                sb.Append(CsvEscape(info.Path)).Append(",");
                sb.Append(CsvEscape(info.Name)).Append(",");
                sb.Append(info.Width).Append(",");
                sb.Append(info.Height).Append(",");
                sb.Append(info.Bytes).Append(",");
                sb.Append(megaBytes.ToString("F3", CultureInfo.InvariantCulture)).Append(",");
                sb.Append(info.Format).Append(",");
                sb.Append(info.HasMipmap ? "true" : "false").Append(",");
                sb.Append(info.IsReadable ? "true" : "false").Append(",");
                sb.Append(info.HasImporter ? (info.SRGB ? "true" : "false") : "").Append(",");
                sb.Append(info.HasImporter ? info.MaxTextureSize.ToString() : "").Append(",");
                sb.Append(info.HasImporter ? info.TextureType.ToString() : "").Append(",");
                sb.Append(info.HasImporter ? (info.StreamingMipmaps ? "true" : "false") : "").Append(",");
                sb.Append(info.HasImporter ? info.AnisoLevel.ToString() : "").Append(",");
                sb.Append(info.HasImporter ? info.FilterMode.ToString() : "").Append(",");
                sb.Append(info.HasImporter ? info.WrapMode.ToString() : "").Append(",");
                sb.Append(info.HasImporter ? (info.AlphaIsTransparency ? "true" : "false") : "").Append(",");
                sb.Append(info.HasImporter ? (info.CrunchedCompression ? "true" : "false") : "").Append(",");
                sb.Append(info.HasImporter ? info.AlphaSource.ToString() : "").Append(",");
                sb.Append(info.AndroidOverridden ? "true" : "false").Append(",");
                sb.Append(info.AndroidOverridden ? info.AndroidMaxTextureSize.ToString() : "").Append(",");
                sb.Append(info.AndroidOverridden ? info.AndroidFormat.ToString() : "").Append(",");
                int maxDim = Math.Max(info.Width, info.Height);
                int effectiveMaxSize = (info.HasImporter && info.MaxTextureSize > 0)
                    ? Math.Min(maxDim, info.MaxTextureSize) : maxDim;
                sb.Append(effectiveMaxSize).Append(",");
                sb.Append(info.Issues.Count).Append(",");
                sb.AppendLine(CsvEscape(string.Join(" / ", info.Issues.ToArray())));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            _scanStatus = "CSVを保存しました: " + path;
        }
        catch (Exception e)
        {
            _scanStatus = "CSV保存に失敗: " + e.Message;
        }
        Repaint();
    }

    private static string CsvEscape(string value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{0:F2} GB", bytes / (1024f * 1024f * 1024f));
        }
        if (bytes >= 1024L * 1024L)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{0:F1} MB", bytes / (1024f * 1024f));
        }
        if (bytes >= 1024L)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{0:F1} KB", bytes / 1024f);
        }
        return bytes + " B";
    }

    // ---- 自動更新 ----
    // マニフェスト(JSON): {"version":"1.1.0","url":"https://.../VRCTextureAuditor.cs","sha256":"...","notes":"..."}
    // 新版があればダウンロードし、SHA256を照合してから自分自身を置き換える（旧版は .bak.txt に退避）。

    private void CheckForUpdate(bool silent)
    {
        if (_updateInProgress) return;
        string manifestUrl = EditorPrefs.GetString(ManifestUrlKey, DefaultManifestUrl);
        if (string.IsNullOrEmpty(manifestUrl))
        {
            if (!silent) _updateStatus = "マニフェストURLが未設定です。";
            return;
        }
        if (!manifestUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            _updateStatus = "マニフェストURLは https:// で始まる必要があります。";
            return;
        }

        _updateInProgress = true;
        _updateStatus = "更新を確認中…";
        UnityWebRequest request = UnityWebRequest.Get(manifestUrl);
        request.timeout = 30;
        request.SendWebRequest().completed += delegate (AsyncOperation operation)
        {
            bool success = request.result == UnityWebRequest.Result.Success;
            string error = request.error;
            string manifestText = success ? request.downloadHandler.text : null;
            request.Dispose();
            _updateInProgress = false;

            if (!success)
            {
                if (!silent && _updateRetryCount < 1)
                {
                    _updateRetryCount++;
                    _updateStatus = "更新確認に失敗したため再試行します…";
                    Repaint();
                    CheckForUpdate(false);
                    return;
                }
                _updateRetryCount = 0;
                if (!silent) _updateStatus = "更新確認に失敗: " + error;
                Repaint();
                return;
            }
            _updateRetryCount = 0;

            UpdateManifest manifest;
            try
            {
                manifest = JsonUtility.FromJson<UpdateManifest>(manifestText);
            }
            catch (Exception e)
            {
                _updateStatus = "マニフェストの解析に失敗: " + e.Message;
                Repaint();
                return;
            }

            if (manifest == null || string.IsNullOrEmpty(manifest.version) ||
                string.IsNullOrEmpty(manifest.url))
            {
                _updateStatus = "マニフェストの形式が不正です。";
                Repaint();
                return;
            }

            Version latest;
            Version current;
            if (!Version.TryParse(manifest.version, out latest) ||
                !Version.TryParse(ToolVersion, out current) ||
                latest <= current)
            {
                _updateStatus = "最新版です (v" + ToolVersion + ")。";
                Repaint();
                return;
            }

            bool autoApply = EditorPrefs.GetBool(AutoApplyKey, true);
            if (!autoApply &&
                !EditorUtility.DisplayDialog("更新があります",
                    "v" + ToolVersion + " → v" + manifest.version + "\n" +
                    manifest.notes + "\n\n適用しますか？",
                    "適用する", "あとで"))
            {
                _updateStatus = "v" + manifest.version + " が利用可能です（未適用）。";
                Repaint();
                return;
            }

            DownloadAndApply(manifest);
        };
    }

    private void DownloadAndApply(UpdateManifest manifest)
    {
        if (_updateInProgress) return;
        if (!manifest.url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            _updateStatus = "更新ファイルのURLは https:// で始まる必要があります。";
            Repaint();
            return;
        }
        if (string.IsNullOrEmpty(manifest.sha256) || manifest.sha256.Trim().Length != 64)
        {
            _updateStatus = "マニフェストにsha256が無いため更新を中止しました。";
            Repaint();
            return;
        }

        _updateInProgress = true;
        _updateStatus = "v" + manifest.version + " をダウンロード中…";
        if (!string.IsNullOrEmpty(manifest.notes))
        {
            _updateStatus += "\n" + manifest.notes;
        }
        Repaint();

        UnityWebRequest request = UnityWebRequest.Get(manifest.url);
        request.timeout = 60;
        request.SendWebRequest().completed += delegate (AsyncOperation operation)
        {
            bool success = request.result == UnityWebRequest.Result.Success;
            string error = request.error;
            byte[] bytes = success ? request.downloadHandler.data : null;
            request.Dispose();
            _updateInProgress = false;

            if (!success)
            {
                _updateStatus = "ダウンロードに失敗: " + error;
                Repaint();
                return;
            }
            if (bytes == null || bytes.Length == 0)
            {
                _updateStatus = "ダウンロード内容が空のため更新を中止しました。";
                Repaint();
                return;
            }

            // 中身が本当にこのツールの新版かを確認（誤配布・HTMLエラーページ対策）
            string text = Encoding.UTF8.GetString(bytes);
            if (!text.Contains("class VRCTextureAuditor") ||
                !text.Contains("ToolVersion = \"" + manifest.version + "\""))
            {
                _updateStatus = "ダウンロード内容が想定と違うため更新を中止しました。";
                Repaint();
                return;
            }

            using (SHA256 sha = SHA256.Create())
            {
                string actual = BitConverter.ToString(sha.ComputeHash(bytes))
                    .Replace("-", "").ToLowerInvariant();
                if (!string.Equals(actual, manifest.sha256.Trim().ToLowerInvariant(),
                        StringComparison.Ordinal))
                {
                    _updateStatus = "SHA256が一致しないため更新を中止しました。";
                    Repaint();
                    return;
                }
            }

            MonoScript script = MonoScript.FromScriptableObject(this);
            string assetPath = script != null ? AssetDatabase.GetAssetPath(script) : null;
            if (string.IsNullOrEmpty(assetPath))
            {
                _updateStatus = "自分のスクリプトの場所を特定できませんでした。";
                Repaint();
                return;
            }

            try
            {
                string fullPath = Path.GetFullPath(assetPath);
                File.Copy(fullPath, fullPath + ".bak.txt", true);
                File.WriteAllBytes(fullPath, bytes);
                _updateStatus = "v" + manifest.version +
                    " に更新しました。再コンパイル後に反映されます。";
                AssetDatabase.Refresh();
            }
            catch (Exception e)
            {
                _updateStatus = "更新の適用に失敗: " + e.Message;
            }
            Repaint();
        };
    }

    private void Rollback()
    {
        if (_updateInProgress)
        {
            _updateStatus = "更新処理中です。終わってから戻してください。";
            return;
        }
        MonoScript script = MonoScript.FromScriptableObject(this);
        string assetPath = script != null ? AssetDatabase.GetAssetPath(script) : null;
        if (string.IsNullOrEmpty(assetPath))
        {
            _updateStatus = "自分のスクリプトの場所を特定できませんでした。";
            return;
        }
        string fullPath = Path.GetFullPath(assetPath);
        string backup = fullPath + ".bak.txt";
        if (!File.Exists(backup))
        {
            _updateStatus = "戻せる旧版 (.bak.txt) がありません。";
            return;
        }
        if (!EditorUtility.DisplayDialog("前バージョンに戻す",
                "現在のファイルを .bak.txt の内容で置き換えます。よろしいですか？",
                "戻す", "やめる"))
        {
            return;
        }
        try
        {
            File.Copy(backup, fullPath, true);
            _updateStatus = "前バージョンに戻しました。再コンパイル後に反映されます。";
            AssetDatabase.Refresh();
        }
        catch (Exception e)
        {
            _updateStatus = "ロールバックに失敗: " + e.Message;
        }
    }
}
