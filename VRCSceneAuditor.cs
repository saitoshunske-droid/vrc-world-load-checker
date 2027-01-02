// VRCSceneAuditor.cs  v1.5.1  (Nautilus-II)
// VRChatワールドのシーンの整理・健全性を点検するためのEditor拡張。
// 負荷（ポリゴン数など）ではなく、Missing Script・空オブジェクト・命名の乱れ・
// 深すぎる階層・参照切れの疑いといった「散らかり」を見つけるためのもの。
// 検出のみで、シーンを自動で変更することはしない。
// 使い方: Assets/Editor フォルダに入れて、メニュー Tools > Nautilus-II > Scene Auditor
// Unity 2022.3 想定。VRChat SDKへの直接依存はない（UdonBehaviour等は型名で判定）。

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;

public class VRCSceneAuditor : EditorWindow
{
    public const string ToolVersion = "1.5.1";

    private const string ManifestUrlKey = "VRCSceneAuditor.ManifestUrl";
    private const string DefaultManifestUrl = "https://raw.githubusercontent.com/saitoshunske-droid/vrc-world-load-checker/main/manifest-scene.json";
    private const string AutoApplyKey = "VRCSceneAuditor.AutoApply";
    private const string LastCheckKey = "VRCSceneAuditor.LastCheckUtc";

    private const int DeepThreshold = 15;
    private const float FarDistance = 10000f;
    private const float ScaleLimit = 100f;
    private const int MaxIssuesPerCategory = 500;
    private const int MaxReportIssuesPerCategory = 100;

    [Serializable]
    private class UpdateManifest
    {
        public string version;
        public string url;
        public string sha256;
        public string notes;
    }

    private class Issue
    {
        public string Label;
        public UnityEngine.Object Target;

        public Issue(string label, UnityEngine.Object target)
        {
            Label = label;
            Target = target;
        }
    }

    private class Category
    {
        public string Key;
        public string Title;
        public bool Foldout;
        public int Total;
        public readonly List<Issue> Issues = new List<Issue>();

        public Category(string key, string title, bool foldout)
        {
            Key = key;
            Title = title;
            Foldout = foldout;
        }

        public void Add(string label, UnityEngine.Object target)
        {
            Total++;
            if (Issues.Count < MaxIssuesPerCategory)
            {
                Issues.Add(new Issue(label, target));
            }
        }
    }

    private struct Node
    {
        public Transform Transform;
        public int Depth;
    }

    // デフォルト名として扱う名前。CameraやDirectional Light、Canvas、EventSystemのような
    // 標準名のまま使うことが多いものは、意図的に残す前提で対象外にしている。
    private static readonly HashSet<string> DefaultNames = new HashSet<string>
    {
        "GameObject", "New GameObject", "Empty",
        "Cube", "Sphere", "Capsule", "Cylinder", "Plane", "Quad",
        "Particle System",
        "Panel", "Button", "Text", "Text (TMP)", "Image", "Raw Image",
        "Toggle", "Slider", "Scrollbar", "Dropdown", "Input Field", "Scroll View",
    };

    // VRChat SDKのコンポーネント型名（SDK3の名前と、旧SDK2形式の両方）。
    private static readonly HashSet<string> VrcTypeNames = new HashSet<string>
    {
        "VRCPickup", "VRC_Pickup",
        "VRCStation", "VRC_Station",
        "VRCObjectSync", "VRC_ObjectSync",
        "VRCSceneDescriptor", "VRC_SceneDescriptor",
        "VRCMirrorReflection", "VRC_MirrorReflection",
        "VRCUiShape", "VRC_UiShape",
        "VRCPlayerObject", "VRC_PlayerObject",
        "VRCAvatarPedestal", "VRC_AvatarPedestal",
        "VRCPortalMarker", "VRC_PortalMarker",
        "VRCUnityVideoPlayer", "VRCAVProVideoPlayer",
        "VRC_Trigger",
    };

    private Vector2 _scroll;
    private string _filter = "";
    private string _summary = "";
    private string _statsText = "";
    private string _report = "";
    private readonly List<Category> _categories = new List<Category>();
    private readonly Dictionary<string, bool> _foldoutState = new Dictionary<string, bool>();
    private bool _showStats = true;

    private string _updateStatus = "";
    private string _exportStatus = "";
    private int _updateRetryCount;
    private bool _updateInProgress;

    [MenuItem("Tools/Nautilus-II/Scene Auditor")]
    public static void Open()
    {
        VRCSceneAuditor window = GetWindow<VRCSceneAuditor>("Scene Auditor");
        window.minSize = new Vector2(420f, 480f);
    }

    private void OnEnable()
    {
        // 起動時の自動チェック（24時間に1回まで、マニフェストURL設定時のみ）
        string url = EditorPrefs.GetString(ManifestUrlKey, DefaultManifestUrl);
        if (string.IsNullOrEmpty(url)) return;
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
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
        EditorGUILayout.LabelField(
            "Scene Auditor  v" + ToolVersion + "（Nautilus-II）", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(
            "開いているシーンの整理・健全性を点検します。負荷ではなく、Missing Scriptや空オブジェクト、" +
            "命名の乱れ、深すぎる階層などを見つけるためのものです。検出のみで、シーンは変更しません。",
            MessageType.Info);

        if (GUILayout.Button("シーンを点検", GUILayout.Height(28f)))
        {
            Scan();
        }

        EditorGUI.BeginDisabledGroup(string.IsNullOrEmpty(_report));
        if (GUILayout.Button("レポートをコピー"))
        {
            EditorGUIUtility.systemCopyBuffer = _report;
        }
        if (GUILayout.Button("要約だけコピー"))
        {
            EditorGUIUtility.systemCopyBuffer = _summary;
        }
        if (GUILayout.Button("レポートをファイル保存"))
        {
            ExportReport();
        }
        if (GUILayout.Button("検出リストをCSV保存"))
        {
            ExportCsv();
        }
        EditorGUI.EndDisabledGroup();
        if (!string.IsNullOrEmpty(_exportStatus))
        {
            EditorGUILayout.HelpBox(_exportStatus, MessageType.Info);
        }

        if (!string.IsNullOrEmpty(_summary))
        {
            EditorGUILayout.LabelField(_summary, EditorStyles.wordWrappedLabel);
        }

        _filter = EditorGUILayout.TextField("検出リストの絞り込み", _filter);
        if (!string.IsNullOrEmpty(_filter) && _categories.Count > 0)
        {
            int matchedTotal = 0;
            foreach (Category matchedCategory in _categories)
            {
                if (MatchesFilter(matchedCategory.Title))
                {
                    matchedTotal += matchedCategory.Issues.Count;
                }
                else
                {
                    foreach (Issue matchedIssue in matchedCategory.Issues)
                    {
                        if (MatchesFilter(matchedIssue.Label)) matchedTotal++;
                    }
                }
            }
            EditorGUILayout.LabelField("絞り込み一致（表示分）: " +
                matchedTotal.ToString("N0") + "件");
        }

        _scroll = EditorGUILayout.BeginScrollView(_scroll);

        if (_categories.Count == 0)
        {
            EditorGUILayout.LabelField("まだ点検していません。「シーンを点検」を押してください。");
        }
        else
        {
            bool filtering = !string.IsNullOrEmpty(_filter);
            foreach (Category category in _categories)
            {
                if (category.Total == 0)
                {
                    EditorGUILayout.LabelField("・" + category.Title + ": 0件");
                    continue;
                }

                string header = category.Title + "  " + category.Total.ToString("N0") + "件";
                if (category.Total > category.Issues.Count)
                {
                    header += "（表示は先頭" + category.Issues.Count.ToString("N0") + "件まで）";
                }
                // カテゴリ名に一致したら、そのカテゴリの検出を全部表示する
                bool categoryMatches = filtering && MatchesFilter(category.Title);
                if (filtering)
                {
                    int matching = 0;
                    foreach (Issue issue in category.Issues)
                    {
                        if (categoryMatches || MatchesFilter(issue.Label)) matching++;
                    }
                    header += "（絞り込み一致 " + matching.ToString("N0") + "件）";
                }

                bool show = EditorGUILayout.Foldout(category.Foldout, header, true);
                if (show != category.Foldout)
                {
                    category.Foldout = show;
                    _foldoutState[category.Key] = show;
                }

                // 絞り込み中は折りたたみ状態によらず一致分を表示する
                if (!show && !filtering) continue;
                foreach (Issue issue in category.Issues)
                {
                    if (!categoryMatches && !MatchesFilter(issue.Label)) continue;
                    if (GUILayout.Button(issue.Label, EditorStyles.linkLabel) && issue.Target != null)
                    {
                        Selection.activeObject = issue.Target;
                        EditorGUIUtility.PingObject(issue.Target);
                    }
                }
            }
        }

        if (!string.IsNullOrEmpty(_statsText))
        {
            EditorGUILayout.Space();
            _showStats = EditorGUILayout.Foldout(
                _showStats, "統計（レイヤー／タグ／Static／Udon・VRC）", true);
            if (_showStats)
            {
                EditorGUILayout.TextArea(_statsText);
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

    private void ExportCsv()
    {
        string path = EditorUtility.SaveFilePanel(
            "検出リストをCSV保存", "",
            "scene-audit-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv", "csv");
        if (string.IsNullOrEmpty(path)) return;
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("no,categoryKey,category,label,targetName,targetType");
        int issueNo = 0;
        foreach (Category category in _categories)
        {
            foreach (Issue issue in category.Issues)
            {
                issueNo++;
                string targetName = issue.Target != null ? issue.Target.name : "";
                string targetType = issue.Target != null
                    ? issue.Target.GetType().Name : "";
                sb.AppendLine(issueNo + "," + CsvEscape(category.Key) + "," +
                    CsvEscape(category.Title) + "," + CsvEscape(issue.Label) + "," +
                    CsvEscape(targetName) + "," + CsvEscape(targetType));
            }
        }
        try
        {
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            _exportStatus = "CSVを保存しました: " + path;
        }
        catch (Exception e)
        {
            _exportStatus = "CSV保存に失敗: " + e.Message;
        }
        Repaint();
    }

    private void ExportReport()
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string path = EditorUtility.SaveFilePanel(
            "レポートを保存", "", "scene-audit-report-" + stamp + ".txt", "txt");
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            File.WriteAllText(path, _report, new UTF8Encoding(true));
            _exportStatus = "レポートを保存しました: " + path;
        }
        catch (Exception e)
        {
            _exportStatus = "レポート保存に失敗: " + e.Message;
        }
        Repaint();
    }

    private static string CsvEscape(string value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private Category CreateCategory(string key, string title, bool defaultFoldout)
    {
        bool foldout = defaultFoldout;
        bool saved;
        if (_foldoutState.TryGetValue(key, out saved)) foldout = saved;
        Category category = new Category(key, title, foldout);
        _categories.Add(category);
        return category;
    }

    private void Scan()
    {
        _categories.Clear();
        Category missingScript = CreateCategory("missingScript", "Missing Script", true);
        Category missingPrefab = CreateCategory("missingPrefab", "Missing Prefab / Prefab接続切れ", true);
        Category brokenRef = CreateCategory("brokenRef", "参照切れの疑い（nullマテリアル等）", true);
        Category udonDuplicate = CreateCategory("udonDuplicate", "UdonBehaviourの重複付与", true);
        Category extremeScale = CreateCategory("extremeScale", "極端なスケール（0 または絶対値100超）", false);
        Category negativeScale = CreateCategory("negativeScale", "負のスケール（鏡像反転）", false);
        Category farPosition = CreateCategory("farPosition", "原点から遠い位置（10000m超）", false);
        Category deepHierarchy = CreateCategory("deepHierarchy", "深い階層（深さ15超、ルートを深さ1とする）", false);
        Category emptyObject = CreateCategory("emptyObject", "空のGameObject（Transformのみ・子なし）", false);
        Category duplicateSibling = CreateCategory("duplicateSibling", "同名の兄弟オブジェクト", false);
        Category defaultName = CreateCategory("defaultName", "デフォルト名のまま", false);
        Category nameSpace = CreateCategory("nameSpace", "命名のスペース乱れ（末尾スペース・全角スペース）", false);
        Category inactive = CreateCategory("inactive", "非アクティブのまま（activeSelfがOFF）", false);
        Category editorOnly = CreateCategory("editorOnly", "EditorOnlyタグ（ビルドに含まれない）", false);
        Category duplicateMain = CreateCategory("duplicateMain", "有効なCamera / EventSystemの重複", true);

        int loadedSceneCount = 0;
        for (int i = 0; i < SceneManager.sceneCount; i++)
        {
            if (SceneManager.GetSceneAt(i).isLoaded) loadedSceneCount++;
        }

        int totalObjects = 0;
        int inactiveInHierarchy = 0;
        int inactiveSelf = 0;
        int rootTotal = 0;
        int maxDepth = 0;
        int udonTotal = 0;
        int udonObjects = 0;
        int defaultLayerCount = 0;
        int unnamedLayerCount = 0;
        int untaggedCount = 0;
        int staticAnyCount = 0;
        int cameraCount = 0;
        int enabledCameraCount = 0;
        List<GameObject> audioListeners = new List<GameObject>();
        List<GameObject> enabledCameras = new List<GameObject>();
        List<GameObject> eventSystems = new List<GameObject>();
        int editorOnlyCount = 0;

        List<string> sceneNames = new List<string>();
        List<string> sceneLines = new List<string>();
        Dictionary<string, int> layerCounts = new Dictionary<string, int>();
        Dictionary<string, int> tagCounts = new Dictionary<string, int>();
        Dictionary<string, int> vrcCounts = new Dictionary<string, int>();
        Dictionary<string, int> staticFlagCounts = new Dictionary<string, int>();
        List<string> staticFlagOrder = new List<string>
        {
            "ContributeGI", "OccluderStatic", "OccludeeStatic", "BatchingStatic",
            "NavigationStatic", "OffMeshLinkGeneration", "ReflectionProbeStatic",
        };
        foreach (string flagName in staticFlagOrder)
        {
            staticFlagCounts[flagName] = 0;
        }

        List<Component> componentBuffer = new List<Component>(16);
        List<Node> stack = new List<Node>();

        for (int sceneIndex = 0; sceneIndex < SceneManager.sceneCount; sceneIndex++)
        {
            Scene scene = SceneManager.GetSceneAt(sceneIndex);
            if (!scene.isLoaded) continue;

            string sceneName = string.IsNullOrEmpty(scene.name) ? "(未保存シーン)" : scene.name;
            sceneNames.Add(sceneName);
            GameObject[] roots = scene.GetRootGameObjects();
            rootTotal += roots.Length;

            string sceneState = string.IsNullOrEmpty(scene.path) ? "未保存" : scene.path;
            if (scene.isDirty) sceneState += " / 未保存の変更あり";
            sceneLines.Add(sceneName + ": ルート直下 " + roots.Length.ToString("N0")
                + " 個（" + sceneState + "）");

            string prefix = loadedSceneCount > 1 ? "[" + sceneName + "] " : "";

            CheckDuplicateSiblings(new List<GameObject>(roots), prefix, duplicateSibling);

            stack.Clear();
            for (int i = roots.Length - 1; i >= 0; i--)
            {
                Node node;
                node.Transform = roots[i].transform;
                node.Depth = 1;
                stack.Add(node);
            }

            while (stack.Count > 0)
            {
                Node node = stack[stack.Count - 1];
                stack.RemoveAt(stack.Count - 1);
                Transform t = node.Transform;
                GameObject go = t.gameObject;
                int depth = node.Depth;

                totalObjects++;
                if (depth > maxDepth) maxDepth = depth;
                if (!go.activeInHierarchy) inactiveInHierarchy++;
                if (!go.activeSelf)
                {
                    inactiveSelf++;
                    AddIssue(inactive, go, "非アクティブ（activeSelfがOFF）", prefix);
                }
                if (depth > DeepThreshold)
                {
                    AddIssue(deepHierarchy, go, "深さ " + depth.ToString("N0"), prefix);
                }

                if (t.childCount > 1)
                {
                    List<GameObject> children = new List<GameObject>(t.childCount);
                    for (int i = 0; i < t.childCount; i++)
                    {
                        children.Add(t.GetChild(i).gameObject);
                    }
                    CheckDuplicateSiblings(children, prefix, duplicateSibling);
                }
                for (int i = t.childCount - 1; i >= 0; i--)
                {
                    Node child;
                    child.Transform = t.GetChild(i);
                    child.Depth = depth + 1;
                    stack.Add(child);
                }

                // 命名
                string objectName = go.name;
                if (IsDefaultName(objectName))
                {
                    AddIssue(defaultName, go, "デフォルト名「" + objectName + "」", prefix);
                }
                if (objectName.Trim().Length == 0)
                {
                    AddIssue(nameSpace, go,
                        "名前が空白のみです（検索・参照で見つけにくくなります）", prefix);
                }
                bool trailingSpace = objectName.Length > 0
                    && (objectName[objectName.Length - 1] == ' '
                        || objectName[objectName.Length - 1] == '\t'
                        || objectName[objectName.Length - 1] == '\u3000');
                bool fullWidthSpace = objectName.IndexOf('\u3000') >= 0;
                if (trailingSpace || fullWidthSpace)
                {
                    List<string> reasons = new List<string>();
                    if (trailingSpace) reasons.Add("末尾にスペース");
                    if (fullWidthSpace) reasons.Add("全角スペースを含む");
                    AddIssue(nameSpace, go,
                        string.Join("・", reasons.ToArray()) + "「" + objectName + "」", prefix);
                }

                // レイヤー / タグ / Static
                string layerName = LayerMask.LayerToName(go.layer);
                string layerKey;
                if (string.IsNullOrEmpty(layerName))
                {
                    unnamedLayerCount++;
                    layerKey = "Layer " + go.layer + "（名前なし）";
                }
                else
                {
                    layerKey = layerName + " (Layer " + go.layer + ")";
                }
                Increment(layerCounts, layerKey);
                if (go.layer == 0) defaultLayerCount++;

                string tag;
                try
                {
                    tag = go.tag;
                }
                catch (Exception)
                {
                    tag = "(未定義タグ)";
                    AddIssue(brokenRef, go, "未定義のタグが設定されています", prefix);
                }
                if (string.IsNullOrEmpty(tag)) tag = "Untagged";
                Increment(tagCounts, tag);
                if (tag == "Untagged") untaggedCount++;
                if (tag == "EditorOnly")
                {
                    editorOnlyCount++;
                    AddIssue(editorOnly, go, "EditorOnlyタグが付いています（ビルドに含まれません）", prefix);
                }

                StaticEditorFlags flags = GameObjectUtility.GetStaticEditorFlags(go);
                if (flags != 0) staticAnyCount++;
                CountStaticFlag(flags, StaticEditorFlags.ContributeGI, "ContributeGI", staticFlagCounts);
                CountStaticFlag(flags, StaticEditorFlags.OccluderStatic, "OccluderStatic", staticFlagCounts);
                CountStaticFlag(flags, StaticEditorFlags.OccludeeStatic, "OccludeeStatic", staticFlagCounts);
                CountStaticFlag(flags, StaticEditorFlags.BatchingStatic, "BatchingStatic", staticFlagCounts);
                CountStaticFlag(flags, StaticEditorFlags.NavigationStatic, "NavigationStatic", staticFlagCounts);
                CountStaticFlag(flags, StaticEditorFlags.OffMeshLinkGeneration, "OffMeshLinkGeneration", staticFlagCounts);
                CountStaticFlag(flags, StaticEditorFlags.ReflectionProbeStatic, "ReflectionProbeStatic", staticFlagCounts);

                // スケール / 位置
                Vector3 scale = t.localScale;
                if (IsExtremeScale(scale.x) || IsExtremeScale(scale.y) || IsExtremeScale(scale.z))
                {
                    AddIssue(extremeScale, go,
                        "localScale = (" + FormatFloat(scale.x) + ", " + FormatFloat(scale.y)
                        + ", " + FormatFloat(scale.z) + ")", prefix);
                }
                if (scale.x == 0f || scale.y == 0f || scale.z == 0f)
                {
                    AddIssue(brokenRef, go,
                        "localScaleに0があります (" + FormatFloat(scale.x) + ", "
                        + FormatFloat(scale.y) + ", " + FormatFloat(scale.z)
                        + ")。子オブジェクトも含めて表示・判定が消える場合があります", prefix);
                }
                if (scale.x < 0f || scale.y < 0f || scale.z < 0f)
                {
                    AddIssue(negativeScale, go,
                        "localScaleに負の値があります (" + FormatFloat(scale.x) + ", "
                        + FormatFloat(scale.y) + ", " + FormatFloat(scale.z)
                        + ")。法線・面の向きが反転する場合があります", prefix);
                }
                Vector3 position = t.position;
                if (float.IsNaN(position.x) || float.IsNaN(position.y) || float.IsNaN(position.z)
                    || float.IsInfinity(position.x) || float.IsInfinity(position.y)
                    || float.IsInfinity(position.z)
                    || float.IsNaN(scale.x) || float.IsNaN(scale.y) || float.IsNaN(scale.z)
                    || float.IsInfinity(scale.x) || float.IsInfinity(scale.y)
                    || float.IsInfinity(scale.z))
                {
                    AddIssue(brokenRef, go,
                        "位置またはスケールにNaN/Infinityが含まれています（表示・判定が壊れる原因）",
                        prefix);
                }
                float distance = position.magnitude;
                if (distance > FarDistance)
                {
                    AddIssue(farPosition, go,
                        "原点から約 " + distance.ToString("N0") + "m、位置 ("
                        + position.x.ToString("F1") + ", " + position.y.ToString("F1")
                        + ", " + position.z.ToString("F1") + ")", prefix);
                }

                // Prefab（判定できる範囲: インスタンスのルートについて）
                if (PrefabUtility.IsAnyPrefabInstanceRoot(go))
                {
                    PrefabInstanceStatus status = PrefabUtility.GetPrefabInstanceStatus(go);
                    if (status == PrefabInstanceStatus.MissingAsset)
                    {
                        AddIssue(missingPrefab, go, "Prefabアセットが見つかりません", prefix);
                    }
                    else if (status == PrefabInstanceStatus.Disconnected)
                    {
                        AddIssue(missingPrefab, go, "Prefabとの接続が切れています", prefix);
                    }
                }

                // コンポーネント
                componentBuffer.Clear();
                go.GetComponents(componentBuffer);
                int missingCount = 0;
                int udonHere = 0;
                MeshFilter meshFilter = null;
                bool hasEnabledMeshRenderer = false;
                bool hasCanvas = false;
                bool hasEnabledCanvas = false;
                bool hasGraphicRaycaster = false;

                foreach (Component component in componentBuffer)
                {
                    if (component == null)
                    {
                        missingCount++;
                        continue;
                    }

                    MeshFilter filter = component as MeshFilter;
                    if (filter != null) meshFilter = filter;
                    MeshRenderer meshRenderer = component as MeshRenderer;
                    if (meshRenderer != null && meshRenderer.enabled)
                        hasEnabledMeshRenderer = true;

                    Renderer renderer = component as Renderer;
                    if (renderer != null)
                    {
                        CheckMaterials(renderer, go, prefix, brokenRef);
                    }

                    SkinnedMeshRenderer skinned = component as SkinnedMeshRenderer;
                    if (skinned != null && skinned.enabled && go.activeInHierarchy
                        && skinned.sharedMesh == null)
                    {
                        AddIssue(brokenRef, go, "SkinnedMeshRendererのメッシュがnull", prefix);
                    }

                    MeshCollider meshCollider = component as MeshCollider;
                    if (meshCollider != null && meshCollider.enabled && go.activeInHierarchy
                        && meshCollider.sharedMesh == null)
                    {
                        AddIssue(brokenRef, go, "MeshColliderのメッシュがnull", prefix);
                    }

                    Camera camera = component as Camera;
                    if (camera != null)
                    {
                        cameraCount++;
                        if (camera.enabled && go.activeInHierarchy)
                        {
                            enabledCameraCount++;
                            enabledCameras.Add(go);
                        }
                    }
                    // 無効化・非アクティブのAudioListenerは鳴らないので、複数判定の対象外
                    AudioListener listener = component as AudioListener;
                    if (listener != null && listener.enabled && go.activeInHierarchy)
                    {
                        audioListeners.Add(go);
                    }

                    Animator animator = component as Animator;
                    if (animator != null && animator.enabled && go.activeInHierarchy &&
                        animator.runtimeAnimatorController == null)
                    {
                        AddIssue(brokenRef, go,
                            "AnimatorのControllerがnull", prefix);
                    }

                    Canvas canvasComponent = component as Canvas;
                    if (canvasComponent != null)
                    {
                        hasCanvas = true;
                        if (canvasComponent.enabled) hasEnabledCanvas = true;
                        if (canvasComponent.enabled && go.activeInHierarchy
                            && canvasComponent.renderMode == RenderMode.ScreenSpaceOverlay)
                        {
                            AddIssue(brokenRef, go,
                                "ScreenSpaceOverlay Canvas（VRでは表示されません。WorldSpaceへの変更を検討）",
                                prefix);
                        }
                    }

                    AudioSource audioSource = component as AudioSource;
                    if (audioSource != null && audioSource.enabled && go.activeInHierarchy &&
                        audioSource.playOnAwake && audioSource.clip == null)
                    {
                        AddIssue(brokenRef, go,
                            "PlayOnAwakeなのにAudioClipが未設定", prefix);
                    }

                    SpriteRenderer sprite = component as SpriteRenderer;
                    if (sprite != null && sprite.enabled && go.activeInHierarchy &&
                        sprite.sprite == null)
                    {
                        AddIssue(brokenRef, go, "SpriteRendererのスプライトがnull", prefix);
                    }

                    Type type = component.GetType();
                    if (IsUdonType(type))
                    {
                        udonHere++;
                        udonTotal++;
                    }
                    string vrcTypeName = FindVrcTypeName(type);
                    if (vrcTypeName != null) Increment(vrcCounts, vrcTypeName);
                    if (type.Name == "GraphicRaycaster") hasGraphicRaycaster = true;
                    if (type.Name == "EventSystem")
                    {
                        Behaviour behaviour = component as Behaviour;
                        if (behaviour != null && behaviour.enabled && go.activeInHierarchy)
                        {
                            eventSystems.Add(go);
                        }
                    }
                }

                if (hasEnabledCanvas && go.activeInHierarchy && !hasGraphicRaycaster)
                {
                    AddIssue(brokenRef, go,
                        "CanvasにGraphicRaycasterがありません（UI入力が効かない疑い。表示専用なら問題なし）",
                        prefix);
                }
                if (missingCount > 0)
                {
                    AddIssue(missingScript, go,
                        "Missing Scriptが " + missingCount + " 個", prefix);
                }
                if (udonHere > 0) udonObjects++;
                if (udonHere > 1)
                {
                    AddIssue(udonDuplicate, go,
                        "UdonBehaviourが " + udonHere + " 個付いています", prefix);
                }
                if (meshFilter != null && hasEnabledMeshRenderer && go.activeInHierarchy
                    && meshFilter.sharedMesh == null)
                {
                    AddIssue(brokenRef, go,
                        "MeshFilterのメッシュがnull（MeshRendererあり）", prefix);
                }
                if (componentBuffer.Count == 1 && t.childCount == 0)
                {
                    AddIssue(emptyObject, go, "空のGameObject（Transformのみ・子なし）", prefix);
                }
            }
        }

        // AudioListenerはシーンに1つが原則。複数あると警告が出て音がおかしくなる
        if (audioListeners.Count > 1)
        {
            foreach (GameObject listenerGo in audioListeners)
            {
                brokenRef.Add(GetPath(listenerGo.transform)
                    + " — AudioListenerが複数あります（合計 "
                    + audioListeners.Count + " 個）", listenerGo);
            }
        }

        // 有効なCameraが複数あると描画が重なり、EventSystemが複数あるとUI入力が競合する
        if (enabledCameras.Count > 1)
        {
            foreach (GameObject cameraGo in enabledCameras)
            {
                duplicateMain.Add(GetPath(cameraGo.transform)
                    + " — 有効なCameraが複数あります（合計 "
                    + enabledCameras.Count + " 個。RenderTexture用途など意図的な場合は問題なし）", cameraGo);
            }
        }
        if (eventSystems.Count > 1)
        {
            foreach (GameObject eventGo in eventSystems)
            {
                duplicateMain.Add(GetPath(eventGo.transform)
                    + " — 有効なEventSystemが複数あります（合計 "
                    + eventSystems.Count + " 個）", eventGo);
            }
        }

        int totalDetected = 0;
        foreach (Category category in _categories)
        {
            totalDetected += category.Total;
        }

        _summary = "[要約] " + string.Join(", ", sceneNames.ToArray())
            + ": オブジェクト " + totalObjects.ToString("N0")
            + " / 検出 " + totalDetected.ToString("N0") + "件"
            + "（Missing Script " + missingScript.Total.ToString("N0")
            + "・空 " + emptyObject.Total.ToString("N0")
            + "・デフォルト名 " + defaultName.Total.ToString("N0") + "）"
            + " / ルート直下 " + rootTotal.ToString("N0")
            + " / 最大の深さ " + maxDepth.ToString("N0")
            + " / UdonBehaviour " + udonTotal.ToString("N0")
            + " / " + DateTime.Now.ToString("yyyy-MM-dd HH:mm");

        StringBuilder stats = new StringBuilder();
        stats.AppendLine("[シーン]");
        foreach (string line in sceneLines)
        {
            stats.AppendLine(line);
        }
        stats.AppendLine("GameObject合計: " + totalObjects.ToString("N0")
            + "（非アクティブ: 階層込み " + inactiveInHierarchy.ToString("N0")
            + " / activeSelfがOFF " + inactiveSelf.ToString("N0") + "）");
        stats.AppendLine("ルート直下の合計: " + rootTotal.ToString("N0")
            + " / 最大の深さ: " + maxDepth.ToString("N0") + "（ルートを深さ1とする）");
        stats.AppendLine();
        stats.AppendLine("[カテゴリ別検出数]");
        foreach (Category category in _categories)
        {
            stats.AppendLine(category.Title + ": " + category.Total.ToString("N0") + "件");
        }
        stats.AppendLine("検出合計: " + totalDetected.ToString("N0") + "件");
        stats.AppendLine();
        stats.AppendLine("[Udon / VRC]");
        stats.AppendLine("UdonBehaviour: " + udonTotal.ToString("N0") + " 個"
            + "（付いているオブジェクト " + udonObjects.ToString("N0")
            + " / 重複付与 " + udonDuplicate.Total.ToString("N0") + " 件）");
        if (vrcCounts.Count == 0)
        {
            stats.AppendLine("VRC系コンポーネント（型名判定）: 検出なし");
        }
        else
        {
            stats.AppendLine("VRC系コンポーネント（型名判定）:");
            AppendCounts(stats, vrcCounts, 0);
        }
        stats.AppendLine("Camera: " + cameraCount.ToString("N0")
            + "（有効かつアクティブ " + enabledCameraCount.ToString("N0") + "）"
            + " / AudioListener（有効かつアクティブのみ）: "
            + audioListeners.Count.ToString("N0"));
        stats.AppendLine();
        stats.AppendLine("[レイヤー]");
        stats.AppendLine("Default (Layer 0): " + defaultLayerCount.ToString("N0")
            + " (" + Percent(defaultLayerCount, totalObjects) + "%)"
            + " / 名前のないレイヤー: " + unnamedLayerCount.ToString("N0"));
        AppendCounts(stats, layerCounts, totalObjects);
        stats.AppendLine();
        stats.AppendLine("[タグ]");
        stats.AppendLine("Untagged: " + untaggedCount.ToString("N0")
            + " (" + Percent(untaggedCount, totalObjects) + "%)");
        AppendCounts(stats, tagCounts, totalObjects);
        stats.AppendLine();
        stats.AppendLine("[Staticフラグ]");
        stats.AppendLine("いずれかのStaticフラグあり: " + staticAnyCount.ToString("N0")
            + " (" + Percent(staticAnyCount, totalObjects) + "%)");
        foreach (string flagName in staticFlagOrder)
        {
            stats.AppendLine(flagName + ": "
                + staticFlagCounts[flagName].ToString("N0"));
        }
        stats.AppendLine();
        stats.AppendLine("[メモ] ※目安。非アクティブやデフォルト名などは意図的な場合もあります");
        if (missingScript.Total > 0)
        {
            stats.AppendLine("- Missing Scriptがある。スクリプトの削除・移動・GUID切れを確認");
        }
        if (missingPrefab.Total > 0)
        {
            stats.AppendLine("- Missing Prefab / 接続切れがある。アセットの場所とGUIDを確認");
        }
        if (rootTotal > 100)
        {
            stats.AppendLine("- ルート直下のオブジェクトが多い。グループ用の親でまとめると探しやすくなる");
        }
        if (maxDepth > DeepThreshold)
        {
            stats.AppendLine("- 階層が深い場所がある。入れ子の理由が無い段は浅くできないか確認");
        }
        if (totalObjects > 0 && untaggedCount == totalObjects)
        {
            stats.AppendLine("- 全てUntagged。タグ運用をしていないなら問題なし");
        }
        if (totalObjects > 0 && defaultLayerCount == totalObjects)
        {
            stats.AppendLine("- 全てDefaultレイヤー。レイヤー運用をしていないなら問題なし");
        }
        if (negativeScale.Total > 0)
        {
            stats.AppendLine("- 負のスケールのオブジェクトがある。鏡像反転が意図的か、法線と当たり判定を確認");
        }
        if (editorOnlyCount > 0)
        {
            stats.AppendLine("- EditorOnlyタグのオブジェクトがある。ビルドに含まれない前提か、付け忘れ・付け間違いか確認");
        }
        if (unnamedLayerCount > 0)
        {
            stats.AppendLine("- 名前のないレイヤーを使っているオブジェクトがある。レイヤー名の設定を確認");
        }
        if (totalObjects > 0 && staticAnyCount == 0)
        {
            stats.AppendLine("- Staticフラグが1つも無い。動かない物はベイクやバッチングの対象か確認");
        }
        stats.AppendLine("- 全てのSerializeFieldのnullは対象外（意図的な空欄と区別できないため）。"
            + "マテリアル・メッシュ等の目立つ参照切れだけを検出している");
        stats.AppendLine("- 検出のみで自動修正はしない。直すかどうかは中身を見て判断すること");

        _statsText = stats.ToString();

        StringBuilder report = new StringBuilder();
        report.AppendLine(_summary);
        report.AppendLine();
        report.Append(_statsText);
        report.AppendLine();
        report.AppendLine("[検出リスト]");
        if (totalDetected == 0)
        {
            report.AppendLine("検出なし");
        }
        foreach (Category category in _categories)
        {
            if (category.Total == 0) continue;
            report.AppendLine("## " + category.Title + "（" + category.Total.ToString("N0") + "件）");
            int shown = 0;
            foreach (Issue issue in category.Issues)
            {
                if (shown >= MaxReportIssuesPerCategory) break;
                report.AppendLine("- " + issue.Label);
                shown++;
            }
            if (category.Total > shown)
            {
                report.AppendLine("- ほか " + (category.Total - shown).ToString("N0") + "件");
            }
        }
        _report = report.ToString();
        Repaint();
    }

    private void AddIssue(Category category, GameObject go, string detail, string prefix)
    {
        string label = prefix + GetPath(go.transform) + " — " + detail;
        category.Add(label, go);
    }

    private void CheckDuplicateSiblings(List<GameObject> siblings, string prefix, Category category)
    {
        if (siblings.Count < 2) return;
        Dictionary<string, int> counts = new Dictionary<string, int>();
        foreach (GameObject go in siblings)
        {
            Increment(counts, go.name);
        }
        foreach (GameObject go in siblings)
        {
            int count;
            if (counts.TryGetValue(go.name, out count) && count > 1)
            {
                AddIssue(category, go, "同名の兄弟が " + count + " 個あります", prefix);
            }
        }
    }

    private void CheckMaterials(Renderer renderer, GameObject go, string prefix, Category category)
    {
        string rendererType = renderer.GetType().Name;
        // SpriteMaskはマテリアルを持たないのが通常。無効化・非アクティブのRendererは描かれないので対象外
        if (rendererType == "SpriteMask" || !renderer.enabled || !go.activeInHierarchy) return;
        Material[] materials = renderer.sharedMaterials;
        if (materials == null || materials.Length == 0)
        {
            AddIssue(category, go, rendererType + " のマテリアルスロットが0個", prefix);
            return;
        }

        List<string> nullSlots = new List<string>();
        for (int i = 0; i < materials.Length; i++)
        {
            Material material = materials[i];
            if (material == null)
            {
                nullSlots.Add(i.ToString());
            }
            else if (material.shader == null)
            {
                AddIssue(category, go,
                    "マテリアル「" + material.name + "」のシェーダーがnull", prefix);
            }
            else if (material.shader.name == "Hidden/InternalErrorShader")
            {
                AddIssue(category, go,
                    "マテリアル「" + material.name + "」がエラーシェーダー（ピンク表示の疑い）",
                    prefix);
            }
        }
        if (nullSlots.Count > 0)
        {
            AddIssue(category, go,
                rendererType + " のマテリアルスロット "
                + string.Join(", ", nullSlots.ToArray()) + " がnull", prefix);
        }
    }

    private static bool IsDefaultName(string name)
    {
        if (DefaultNames.Contains(name)) return true;
        if (name.EndsWith("(Clone)")) return true;
        // "Cube (1)" のような連番付きデフォルト名
        int open = name.LastIndexOf(" (", StringComparison.Ordinal);
        if (open > 0 && name.EndsWith(")"))
        {
            string inside = name.Substring(open + 2, name.Length - open - 3);
            if (inside.Length > 0)
            {
                bool allDigits = true;
                for (int i = 0; i < inside.Length; i++)
                {
                    if (inside[i] < '0' || inside[i] > '9') allDigits = false;
                }
                if (allDigits)
                {
                    return IsDefaultName(name.Substring(0, open));
                }
            }
        }
        return false;
    }

    private static bool IsExtremeScale(float value)
    {
        float abs = Math.Abs(value);
        return abs < 0.000001f || abs > ScaleLimit;
    }

    private static bool IsUdonType(Type type)
    {
        while (type != null)
        {
            if (type.Name == "UdonBehaviour" || type.Name == "UdonSharpBehaviour")
            {
                return true;
            }
            type = type.BaseType;
        }
        return false;
    }

    private static string FindVrcTypeName(Type type)
    {
        while (type != null)
        {
            if (VrcTypeNames.Contains(type.Name)) return type.Name;
            type = type.BaseType;
        }
        return null;
    }

    private static void Increment(Dictionary<string, int> counts, string key)
    {
        int count;
        counts.TryGetValue(key, out count);
        counts[key] = count + 1;
    }

    private static void CountStaticFlag(
        StaticEditorFlags flags, StaticEditorFlags flag, string name,
        Dictionary<string, int> counts)
    {
        if ((flags & flag) != 0) counts[name] = counts[name] + 1;
    }

    private static string Percent(int count, int total)
    {
        if (total <= 0) return "0.0";
        return (100.0 * count / total).ToString("F1");
    }

    private static string FormatFloat(float value)
    {
        return value.ToString("G4");
    }

    private static void AppendCounts(StringBuilder sb, Dictionary<string, int> counts, int total)
    {
        List<KeyValuePair<string, int>> entries =
            new List<KeyValuePair<string, int>>(counts);
        entries.Sort(delegate(KeyValuePair<string, int> a, KeyValuePair<string, int> b)
        {
            int byCount = b.Value.CompareTo(a.Value);
            if (byCount != 0) return byCount;
            return string.Compare(a.Key, b.Key, StringComparison.Ordinal);
        });
        foreach (KeyValuePair<string, int> entry in entries)
        {
            string line = entry.Key + ": " + entry.Value.ToString("N0");
            if (total > 0)
            {
                line += " (" + Percent(entry.Value, total) + "%)";
            }
            sb.AppendLine(line);
        }
    }

    private static string GetPath(Transform t)
    {
        List<string> parts = new List<string>();
        while (t != null)
        {
            parts.Add(t.name);
            t = t.parent;
        }
        parts.Reverse();
        return string.Join("/", parts.ToArray());
    }

    // ---- 自動更新 ----
    // マニフェスト(JSON): {"version":"1.1.0","url":"https://.../VRCSceneAuditor.cs","sha256":"...","notes":"..."}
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
        request.SendWebRequest().completed += operation =>
        {
            bool failed = request.result != UnityWebRequest.Result.Success;
            string error = request.error;
            string manifestText = failed ? null : request.downloadHandler.text;
            request.Dispose();
            _updateInProgress = false;

            if (failed)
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
                _updateStatus = silent ? "" : "更新確認に失敗: " + error;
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

            if (manifest == null || string.IsNullOrEmpty(manifest.version)
                || string.IsNullOrEmpty(manifest.url))
            {
                _updateStatus = "マニフェストの形式が不正です。";
                Repaint();
                return;
            }

            Version latest;
            Version current;
            if (!Version.TryParse(manifest.version, out latest)
                || !Version.TryParse(ToolVersion, out current))
            {
                _updateStatus = "マニフェストのバージョン形式が不正です: " + manifest.version;
                Repaint();
                return;
            }
            if (latest <= current)
            {
                _updateStatus = "最新版です (v" + ToolVersion + ")。";
                Repaint();
                return;
            }

            bool autoApply = EditorPrefs.GetBool(AutoApplyKey, true);
            if (!autoApply
                && !EditorUtility.DisplayDialog("更新があります",
                    "v" + ToolVersion + " → v" + manifest.version + "\n"
                    + manifest.notes + "\n\n適用しますか？",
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
            _updateStatus = "マニフェストにSHA256が無いため更新を中止しました。";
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
        request.SendWebRequest().completed += operation =>
        {
            bool failed = request.result != UnityWebRequest.Result.Success;
            string error = request.error;
            byte[] bytes = failed ? null : request.downloadHandler.data;
            request.Dispose();
            _updateInProgress = false;

            if (failed)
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
            if (text.IndexOf("class VRCSceneAuditor", StringComparison.Ordinal) < 0
                || text.IndexOf("ToolVersion = \"" + manifest.version + "\"",
                    StringComparison.Ordinal) < 0)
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

            string assetPath = GetOwnScriptPath();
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
                _updateStatus = "v" + manifest.version
                    + " に更新しました。再コンパイル後に反映されます。";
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
        string assetPath = GetOwnScriptPath();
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

    private string GetOwnScriptPath()
    {
        MonoScript script = MonoScript.FromScriptableObject(this);
        if (script == null) return null;
        return AssetDatabase.GetAssetPath(script);
    }
}
