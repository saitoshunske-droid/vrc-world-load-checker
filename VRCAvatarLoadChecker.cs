// VRCAvatarLoadChecker.cs  v1.5.1
// Nautilus-II
// VRChatアバターの負荷を集計し、重いオブジェクトを特定するためのEditor拡張。
// 使い方: Assets/Editor フォルダに入れて、メニュー Tools > Nautilus-II > Avatar Load Checker
// Unity 2022.3 / C# 9 想定。VRChat SDKへの直接依存はない（アバター固有コンポーネントは型名で判定）。
//
// できること:
//  - Hierarchyで選択中のオブジェクト（未選択ならシーンのルートからアバターらしいもの）をスキャン
//  - ポリゴン数 / Renderer数 / マテリアル数 / テクスチャ推定メモリ / ボーン数 / ブレンドシェイプ数
//  - PhysBone数と影響ボーン推定 / Contact数 / Animatorレイヤー数・パラメータ数
//  - AudioSource数 / ParticleSystem数と最大粒子数 / ライト数 / Missing Script数
//  - 目安ランク（Excellent〜Very Poor）の推定表示 ※公式基準の完全再現ではありません
//  - 重いオブジェクトTop一覧・気になる点リスト（クリックで選択）、レポートのコピー
//  - 自動更新（マニフェスト照合 + SHA256検証 + 自己置換 + ロールバック）

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

public class VRCAvatarLoadChecker : EditorWindow
{
    public const string ToolVersion = "1.5.1";

    private const string ManifestUrlKey = "VRCAvatarLoadChecker.ManifestUrl";
    private const string DefaultManifestUrl = "https://raw.githubusercontent.com/saitoshunske-droid/vrc-world-load-checker/main/manifest-avatar.json";
    private const string AutoApplyKey = "VRCAvatarLoadChecker.AutoApply";
    private const string LastCheckKey = "VRCAvatarLoadChecker.LastCheckUtc";
    private const string MeshTrisThresholdKey = "VRCAvatarLoadChecker.MeshTrisThreshold";
    private const string TextureSizeThresholdKey = "VRCAvatarLoadChecker.TextureSizeThreshold";

    [Serializable]
    private class UpdateManifest
    {
        public string version;
        public string url;
        public string sha256;
        public string notes;
    }

    private class RendererStat
    {
        public Renderer Renderer;
        public long Tris;
        public long Verts;
        public bool Active;
        public bool Enabled;
    }

    private class Issue
    {
        public string Label;
        public UnityEngine.Object Target;
    }

    private class TextureStat
    {
        public Texture Tex;
        public long Bytes;
    }

    private Vector2 _scroll;
    private string _filter = "";
    private string _report = "";
    private string _targetName = "";
    private string _updateStatus = "";
    private string _exportStatus = "";
    private bool _updateInProgress;
    private int _updateRetryCount;
    private bool _showTop = true;
    private bool _showIssues = true;
    private bool _showTextures = true;
    private readonly List<RendererStat> _topRenderers = new List<RendererStat>();
    private readonly List<Issue> _issues = new List<Issue>();
    private readonly List<TextureStat> _topTextures = new List<TextureStat>();

    [MenuItem("Tools/Nautilus-II/Avatar Load Checker")]
    public static void Open()
    {
        GetWindow<VRCAvatarLoadChecker>("Avatar Load Checker");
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

    private void OnGUI()
    {
        EditorGUILayout.LabelField("アバター負荷チェック  v" + ToolVersion + "  (Nautilus-II)", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(
            "Hierarchyで選択中のオブジェクトを対象に集計します。未選択の場合はシーンのルートから" +
            "アバターらしいもの（VRCAvatarDescriptor / Animator + SkinnedMeshRenderer）を自動検出します。" +
            "目安ランクは公式基準の完全再現ではなく、削る場所を探すための推定です。",
            MessageType.Info);

        GameObject selected = Selection.activeGameObject;
        EditorGUILayout.LabelField("選択中: " + (selected != null ? selected.name : "（なし → 自動検出）"));

        if (GUILayout.Button("アバターをスキャン", GUILayout.Height(28)))
        {
            Scan();
        }
        if (!string.IsNullOrEmpty(_report) && GUILayout.Button("レポートをコピー"))
        {
            EditorGUIUtility.systemCopyBuffer = _report;
        }
        if (!string.IsNullOrEmpty(_report) && GUILayout.Button("要約だけコピー"))
        {
            string[] lines = _report.Split('\n');
            int take = Math.Min(3, lines.Length);
            EditorGUIUtility.systemCopyBuffer = string.Join("\n", lines, 0, take);
        }
        if (!string.IsNullOrEmpty(_report) && GUILayout.Button("レポートをファイル保存"))
        {
            ExportReport();
        }
        if (_topRenderers.Count > 0 && GUILayout.Button("Top一覧と気になる点をCSV保存"))
        {
            ExportCsv();
        }
        if (!string.IsNullOrEmpty(_exportStatus))
        {
            EditorGUILayout.HelpBox(_exportStatus, MessageType.Info);
        }
        _filter = EditorGUILayout.TextField("一覧の絞り込み", _filter);
        if (!string.IsNullOrEmpty(_targetName))
        {
            EditorGUILayout.LabelField("前回の対象: " + _targetName);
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

        EditorGUILayout.Space();
        int meshTh = EditorPrefs.GetInt(MeshTrisThresholdKey, 20000);
        int editedMeshTh = EditorGUILayout.IntField("単体メッシュ警告しきい値 (tris)", meshTh);
        if (editedMeshTh != meshTh) EditorPrefs.SetInt(MeshTrisThresholdKey, Math.Max(1000, editedMeshTh));
        int texTh = EditorPrefs.GetInt(TextureSizeThresholdKey, 2048);
        int editedTexTh = EditorGUILayout.IntField("大きいテクスチャ警告しきい値 (px)", texTh);
        if (editedTexTh != texTh) EditorPrefs.SetInt(TextureSizeThresholdKey, Math.Max(256, editedTexTh));

        _scroll = EditorGUILayout.BeginScrollView(_scroll);

        if (!string.IsNullOrEmpty(_report))
        {
            EditorGUILayout.TextArea(_report);
        }

        if (_topRenderers.Count > 0)
        {
            EditorGUILayout.Space();
            _showTop = EditorGUILayout.Foldout(_showTop, "ポリゴン数の多いオブジェクト Top 30（クリックで選択）", true);
            if (_showTop)
            {
                for (int i = 0; i < _topRenderers.Count; i++)
                {
                    RendererStat entry = _topRenderers[i];
                    if (entry.Renderer == null) continue;
                    string label = GetPath(entry.Renderer.transform) + (entry.Active ? "" : "  [非アクティブ]") + (entry.Enabled ? "" : "  [無効]");
                    if (!MatchesFilter(label) && !MatchesFilter(entry.Tris.ToString())) continue;
                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.LabelField(entry.Tris.ToString("N0") + " tris", GUILayout.Width(110));
                    if (GUILayout.Button(label, EditorStyles.linkLabel))
                    {
                        Selection.activeObject = entry.Renderer.gameObject;
                        EditorGUIUtility.PingObject(entry.Renderer.gameObject);
                    }
                    EditorGUILayout.EndHorizontal();
                }
            }
        }

        if (_issues.Count > 0)
        {
            EditorGUILayout.Space();
            _showIssues = EditorGUILayout.Foldout(_showIssues, "気になる点 " + _issues.Count + " 件（クリックで選択）", true);
            if (_showIssues)
            {
                if (!string.IsNullOrEmpty(_filter))
                {
                    int matchedIssues = 0;
                    for (int m = 0; m < _issues.Count; m++)
                    {
                        if (MatchesFilter(_issues[m].Label)) matchedIssues++;
                    }
                    EditorGUILayout.LabelField("絞り込み一致: " +
                        matchedIssues.ToString("N0") + " 件 / 全 " +
                        _issues.Count.ToString("N0") + " 件");
                }
                for (int i = 0; i < _issues.Count; i++)
                {
                    Issue issue = _issues[i];
                    if (!MatchesFilter(issue.Label)) continue;
                    if (GUILayout.Button(issue.Label, EditorStyles.linkLabel) && issue.Target != null)
                    {
                        Selection.activeObject = issue.Target;
                        EditorGUIUtility.PingObject(issue.Target);
                    }
                }
            }
        }

        if (_topTextures.Count > 0)
        {
            EditorGUILayout.Space();
            _showTextures = EditorGUILayout.Foldout(_showTextures, "メモリの大きいテクスチャ Top 20（クリックで選択）", true);
            if (_showTextures)
            {
                for (int i = 0; i < _topTextures.Count; i++)
                {
                    TextureStat entry = _topTextures[i];
                    if (entry.Tex == null) continue;
                    string label = entry.Tex.name + "  (" + entry.Tex.width + "x" + entry.Tex.height + ")";
                    if (!MatchesFilter(label)) continue;
                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.LabelField((entry.Bytes / (1024f * 1024f)).ToString("F1") + " MB", GUILayout.Width(110));
                    if (GUILayout.Button(label, EditorStyles.linkLabel))
                    {
                        Selection.activeObject = entry.Tex;
                        EditorGUIUtility.PingObject(entry.Tex);
                    }
                    EditorGUILayout.EndHorizontal();
                }
            }
        }

        EditorGUILayout.EndScrollView();
    }

    private bool MatchesFilter(string label)
    {
        if (string.IsNullOrEmpty(_filter)) return true;
        return label.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private void ExportReport()
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string path = EditorUtility.SaveFilePanel(
            "レポートを保存", "", "avatar-load-report-" + stamp + ".txt", "txt");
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

    private void ExportCsv()
    {
        string path = EditorUtility.SaveFilePanel(
            "Top一覧と気になる点をCSV保存", "",
            "avatar-load-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv", "csv");
        if (string.IsNullOrEmpty(path)) return;
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("kind,tris,verts,active,enabled,label,bytes,rendererType,targetName,targetType");
        for (int i = 0; i < _topRenderers.Count; i++)
        {
            RendererStat entry = _topRenderers[i];
            if (entry.Renderer == null) continue;
            string label = GetPath(entry.Renderer.transform).Replace("\"", "\"\"");
            sb.AppendLine("renderer," + entry.Tris + "," + entry.Verts + "," +
                entry.Active + "," + entry.Enabled + ",\"" + label + "\",," +
                entry.Renderer.GetType().Name + ",\"" +
                entry.Renderer.name.Replace("\"", "\"\"") + "\",Renderer");
        }
        for (int i = 0; i < _issues.Count; i++)
        {
            string label = _issues[i].Label.Replace("\"", "\"\"");
            UnityEngine.Object issueTarget = _issues[i].Target;
            string targetName = issueTarget != null
                ? issueTarget.name.Replace("\"", "\"\"") : "";
            string targetType = issueTarget != null ? issueTarget.GetType().Name : "";
            sb.AppendLine("issue,,,,,\"" + label + "\",,,\"" +
                targetName + "\"," + targetType);
        }
        for (int i = 0; i < _topTextures.Count; i++)
        {
            TextureStat texEntry = _topTextures[i];
            if (texEntry.Tex == null) continue;
            string texLabel = (texEntry.Tex.name + " (" + texEntry.Tex.width +
                "x" + texEntry.Tex.height + ")").Replace("\"", "\"\"");
            sb.AppendLine("texture,,,,,\"" + texLabel + "\"," + texEntry.Bytes + ",,\"" +
                texEntry.Tex.name.Replace("\"", "\"\"") + "\",Texture");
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

    // ---- 対象の決定 ----

    private GameObject FindTarget()
    {
        GameObject selected = Selection.activeGameObject;
        if (selected != null) return selected;

        Scene scene = EditorSceneManager.GetActiveScene();
        GameObject[] roots = scene.GetRootGameObjects();

        // 1) VRCAvatarDescriptor を持つルートを最優先
        for (int i = 0; i < roots.Length; i++)
        {
            if (HasComponentTypeName(roots[i], "VRCAvatarDescriptor")) return roots[i];
        }
        // 2) Animator と SkinnedMeshRenderer の両方を持つルート
        for (int i = 0; i < roots.Length; i++)
        {
            bool hasAnimator = roots[i].GetComponentInChildren<Animator>(true) != null;
            bool hasSkinned = roots[i].GetComponentInChildren<SkinnedMeshRenderer>(true) != null;
            if (hasAnimator && hasSkinned) return roots[i];
        }
        // 3) SkinnedMeshRenderer を持つ最初のルート
        for (int i = 0; i < roots.Length; i++)
        {
            if (roots[i].GetComponentInChildren<SkinnedMeshRenderer>(true) != null) return roots[i];
        }
        return null;
    }

    private static bool HasComponentTypeName(GameObject root, string typeName)
    {
        Component[] components = root.GetComponentsInChildren<Component>(true);
        for (int i = 0; i < components.Length; i++)
        {
            if (components[i] != null && components[i].GetType().Name == typeName) return true;
        }
        return false;
    }

    // ---- スキャン ----

    private void Scan()
    {
        GameObject target = FindTarget();
        _issues.Clear();
        _topRenderers.Clear();
        _topTextures.Clear();

        if (target == null)
        {
            _targetName = "";
            _report = "[要約] 対象が見つかりませんでした。Hierarchyでアバターのルートを選択してからスキャンしてください。";
            Repaint();
            return;
        }
        _targetName = target.name;

        int objectCount = 0;
        int inactiveObjects = 0;
        int skinnedRenderers = 0;
        int meshRenderers = 0;
        int otherRenderers = 0;
        int materialSlots = 0;
        int materialSlotsVisible = 0;
        int transparentSlots = 0;
        long trisTotal = 0;
        long trisActive = 0;
        long trisActiveEnabled = 0;
        long vertsTotal = 0;
        long boneSlots = 0;
        long blendShapesTotal = 0;
        int physBoneCount = 0;
        int physBoneColliderCount = 0;
        long physBoneAffectedEstimate = 0;
        long physBoneColliderRefs = 0;
        int contactSenders = 0;
        int contactReceivers = 0;
        int descriptorCount = 0;
        int modularAvatarCount = 0;
        int constraintCount = 0;
        int dynamicBoneCount = 0;
        int animatorCount = 0;
        int animatorLayersTotal = 0;
        int animatorLayersMax = 0;
        int animatorParamsTotal = 0;
        int animatorParamsMax = 0;
        int audioSources = 0;
        int audio2d = 0;
        int animatorAlways = 0;
        int particleSystems = 0;
        long particleMaxTotal = 0;
        int lights = 0;
        int shadowLights = 0;
        int missingScripts = 0;
        int clothCount = 0;
        int particleCollision = 0;
        int nullBoneRefs = 0;
        int colliderCount = 0;
        int rigidbodyCount = 0;
        int skinQualityBone4 = 0;
        int particleNoise = 0;
        int particleTrails = 0;
        int particleSubEmitters = 0;
        int audioNoClipPlayOnAwake = 0;
        int cameraCount = 0;
        int audioListenerCount = 0;

        HashSet<Mesh> uniqueMeshes = new HashSet<Mesh>();
        HashSet<Material> uniqueMaterials = new HashSet<Material>();
        HashSet<Shader> uniqueShaders = new HashSet<Shader>();
        HashSet<Texture> uniqueTextures = new HashSet<Texture>();
        HashSet<Transform> uniqueBones = new HashSet<Transform>();
        Dictionary<Mesh, long> meshTrisCache = new Dictionary<Mesh, long>();
        Dictionary<Mesh, long> meshVertsCache = new Dictionary<Mesh, long>();
        List<RendererStat> rendererStats = new List<RendererStat>();
        List<Component> componentBuffer = new List<Component>(16);

        Stack<Transform> stack = new Stack<Transform>();
        stack.Push(target.transform);

        while (stack.Count > 0)
        {
            Transform t = stack.Pop();
            GameObject go = t.gameObject;
            bool active = go.activeInHierarchy;
            objectCount++;
            if (!active) inactiveObjects++;

            for (int i = t.childCount - 1; i >= 0; i--)
            {
                stack.Push(t.GetChild(i));
            }

            componentBuffer.Clear();
            go.GetComponents(componentBuffer);

            MeshFilter meshFilter = null;
            for (int i = 0; i < componentBuffer.Count; i++)
            {
                MeshFilter mf = componentBuffer[i] as MeshFilter;
                if (mf != null) meshFilter = mf;
            }

            for (int i = 0; i < componentBuffer.Count; i++)
            {
                Component c = componentBuffer[i];
                if (c == null)
                {
                    missingScripts++;
                    AddIssue("Missing Script: " + go.name, go);
                    continue;
                }

                SkinnedMeshRenderer smr = c as SkinnedMeshRenderer;
                if (smr != null)
                {
                    skinnedRenderers++;
                    if (smr.bones != null)
                    {
                        boneSlots += smr.bones.Length;
                        int nullBonesHere = 0;
                        for (int b = 0; b < smr.bones.Length; b++)
                        {
                            if (smr.bones[b] != null) uniqueBones.Add(smr.bones[b]);
                            else nullBonesHere++;
                        }
                        if (nullBonesHere > 0)
                        {
                            nullBoneRefs += nullBonesHere;
                            AddIssue("ボーン参照がnullのSkinnedMeshRenderer（" +
                                nullBonesHere + " 本）: " + go.name, go);
                        }
                    }
                    if (smr.sharedMesh != null)
                    {
                        blendShapesTotal += smr.sharedMesh.blendShapeCount;
                    }
                    else
                    {
                        AddIssue("メッシュが未設定のSkinnedMeshRenderer: " + go.name, go);
                    }
                    if (active && smr.enabled && smr.quality == SkinQuality.Bone4)
                    {
                        skinQualityBone4++;
                        AddIssue("Skin Qualityが4 BonesのSkinnedMeshRenderer（スキニング負荷増）: " + go.name, go);
                    }
                    if (active && smr.enabled && smr.updateWhenOffscreen)
                    {
                        AddIssue("Update When Offscreenが有効なSkinnedMeshRenderer（常時スキニング）: " + go.name, go);
                    }
                    if (active && smr.enabled && smr.rootBone == null)
                    {
                        AddIssue("Root Boneが未設定のSkinnedMeshRenderer: " + go.name, go);
                    }
                    AccumulateRenderer(smr, smr.sharedMesh, active, uniqueMeshes, uniqueMaterials,
                        uniqueShaders, uniqueTextures, meshTrisCache, meshVertsCache, rendererStats,
                        ref materialSlots, ref transparentSlots, ref materialSlotsVisible);
                    continue;
                }

                MeshRenderer mr = c as MeshRenderer;
                if (mr != null)
                {
                    meshRenderers++;
                    Mesh mesh = meshFilter != null ? meshFilter.sharedMesh : null;
                    if (mesh == null)
                    {
                        AddIssue("メッシュが未設定のMeshRenderer: " + go.name, go);
                    }
                    AccumulateRenderer(mr, mesh, active, uniqueMeshes, uniqueMaterials,
                        uniqueShaders, uniqueTextures, meshTrisCache, meshVertsCache, rendererStats,
                        ref materialSlots, ref transparentSlots, ref materialSlotsVisible);
                    continue;
                }

                Renderer genericRenderer = c as Renderer;
                if (genericRenderer != null)
                {
                    otherRenderers++;
                    AccumulateRenderer(genericRenderer, null, active, uniqueMeshes, uniqueMaterials,
                        uniqueShaders, uniqueTextures, meshTrisCache, meshVertsCache, rendererStats,
                        ref materialSlots, ref transparentSlots, ref materialSlotsVisible);
                    continue;
                }

                Animator animator = c as Animator;
                if (animator != null)
                {
                    animatorCount++;
                    if (active && animator.enabled &&
                        animator.cullingMode == AnimatorCullingMode.AlwaysAnimate)
                    {
                        animatorAlways++;
                        AddIssue("AnimatorのCulling ModeがAlways Animateです（画面外でも常時評価）: " + go.name, go);
                    }
                    if (animator.runtimeAnimatorController != null)
                    {
                        int layers = animator.layerCount;
                        int parameters = animator.parameterCount;
                        animatorLayersTotal += layers;
                        animatorParamsTotal += parameters;
                        if (layers > animatorLayersMax) animatorLayersMax = layers;
                        if (parameters > animatorParamsMax) animatorParamsMax = parameters;
                    }
                    else if (active && animator.enabled)
                    {
                        AddIssue("AnimatorControllerが未設定のAnimator: " + go.name, go);
                    }
                    if (animator.avatar != null && !animator.avatar.isHuman && go == target)
                    {
                        AddIssue("ルートのAnimatorがHumanoidではありません: " + go.name, go);
                    }
                    if (animator.avatar == null && go == target)
                    {
                        AddIssue("ルートのAnimatorにAvatarが未設定です: " + go.name, go);
                    }
                    if (animator.applyRootMotion && go == target)
                    {
                        AddIssue("ルートのAnimatorでApply Root Motionが有効です（VRChatでは通常無効）: " + go.name, go);
                    }
                    continue;
                }

                ParticleSystem ps = c as ParticleSystem;
                if (ps != null)
                {
                    particleSystems++;
                    // Emissionが無効・非アクティブ（トグル出し分け想定）なら粒子が出ないので
                    // 問題候補と最大粒子数の合計には入れない。ランク用の個数は合計のまま
                    bool emitting = active && ps.emission.enabled;
                    if (emitting && ps.noise.enabled) particleNoise++;
                    if (emitting && ps.trails.enabled) particleTrails++;
                    if (emitting && ps.subEmitters.enabled) particleSubEmitters++;
                    if (emitting && (ps.noise.enabled || ps.trails.enabled || ps.subEmitters.enabled))
                    {
                        string modules = "";
                        if (ps.noise.enabled) modules += "Noise ";
                        if (ps.trails.enabled) modules += "Trails ";
                        if (ps.subEmitters.enabled) modules += "SubEmitters ";
                        AddIssue("重いParticleモジュール有効 (" + modules.Trim() + "): " + go.name, go);
                    }
                    if (emitting && ps.collision.enabled)
                    {
                        particleCollision++;
                        AddIssue("Particle Collision有効（衝突判定が重い）: " + go.name, go);
                    }
                    int maxParticles = ps.main.maxParticles;
                    if (emitting) particleMaxTotal += maxParticles;
                    if (emitting && maxParticles > 1000)
                    {
                        AddIssue("最大粒子数 " + maxParticles.ToString("N0") + ": " + go.name, go);
                    }
                    continue;
                }

                AudioSource audio = c as AudioSource;
                if (audio != null)
                {
                    audioSources++;
                    if (active && audio.enabled && audio.spatialBlend < 0.01f) audio2d++;
                    if (active && audio.enabled && audio.playOnAwake && audio.clip == null)
                    {
                        audioNoClipPlayOnAwake++;
                        AddIssue("PlayOnAwakeなのにAudioClipが未設定: " + go.name, go);
                    }
                    continue;
                }

                Light light = c as Light;
                if (light != null)
                {
                    lights++;
                    if (active && light.enabled && light.shadows != LightShadows.None) shadowLights++;
                    // 無効・非アクティブでもランクには数えられるので候補には残し、状態を明記する
                    AddIssue("アバター内のライト" +
                        ((active && light.enabled) ? "" : "（無効または非アクティブ。ランクには数えられます）") +
                        ": " + go.name, go);
                    continue;
                }

                Cloth cloth = c as Cloth;
                if (cloth != null)
                {
                    clothCount++;
                    if (active && cloth.enabled)
                        AddIssue("Clothが有効です（PhysBoneより重く、VRChatアバターでは通常使いません）: " + go.name, go);
                    continue;
                }
                if (c is Collider)
                {
                    colliderCount++;
                    continue;
                }
                if (c is Rigidbody)
                {
                    rigidbodyCount++;
                    if (active)
                        AddIssue("アバター内にRigidbodyがあります（通常は不要で、意図しない物理挙動の原因になります）: " + go.name, go);
                    continue;
                }
                Camera avatarCamera = c as Camera;
                if (avatarCamera != null)
                {
                    cameraCount++;
                    if (active && avatarCamera.enabled)
                        AddIssue("アバター内にCameraがあります（意図しない描画の原因になります）: " + go.name, go);
                    continue;
                }
                AudioListener avatarListener = c as AudioListener;
                if (avatarListener != null)
                {
                    audioListenerCount++;
                    if (active && avatarListener.enabled)
                        AddIssue("アバター内にAudioListenerがあります（音の聞こえ方がおかしくなる原因）: " + go.name, go);
                    continue;
                }
                if (c is MeshFilter || c is Transform)
                {
                    continue;
                }

                // ここから先はSDK型に依存せず型名で判定
                string typeName = c.GetType().Name;
                if (typeName == "VRCAvatarDescriptor")
                {
                    descriptorCount++;
                }
                else if (typeName == "VRCPhysBone")
                {
                    physBoneCount++;
                    physBoneAffectedEstimate += EstimatePhysBoneAffected(c);
                    physBoneColliderRefs += CountListField(c, "colliders");
                    Transform physBoneRoot = GetTransformField(c, "rootTransform");
                    if (physBoneRoot != null && !physBoneRoot.IsChildOf(target.transform))
                    {
                        AddIssue("PhysBoneのRoot Transformがアバター配下にありません: " + go.name, go);
                    }
                }
                else if (typeName == "VRCPhysBoneCollider")
                {
                    physBoneColliderCount++;
                }
                else if (typeName == "VRCContactSender")
                {
                    contactSenders++;
                }
                else if (typeName == "VRCContactReceiver")
                {
                    contactReceivers++;
                }
                else if (typeName.IndexOf("ModularAvatar", StringComparison.Ordinal) >= 0)
                {
                    modularAvatarCount++;
                }
                else if (typeName.IndexOf("Constraint", StringComparison.Ordinal) >= 0)
                {
                    constraintCount++;
                }
                else if (typeName == "DynamicBone" || typeName == "DynamicBoneCollider")
                {
                    dynamicBoneCount++;
                    AddIssue("DynamicBone（PhysBoneへの移行を検討）: " + go.name, go);
                }
            }
        }

        for (int i = 0; i < rendererStats.Count; i++)
        {
            trisTotal += rendererStats[i].Tris;
            vertsTotal += rendererStats[i].Verts;
            if (rendererStats[i].Active) trisActive += rendererStats[i].Tris;
            if (rendererStats[i].Active && rendererStats[i].Enabled)
            {
                trisActiveEnabled += rendererStats[i].Tris;
            }
        }

        long textureBytes = 0;
        List<TextureStat> textureStats = new List<TextureStat>();
        foreach (Texture tex in uniqueTextures)
        {
            long bytes = UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(tex);
            textureBytes += bytes;
            TextureStat stat = new TextureStat();
            stat.Tex = tex;
            stat.Bytes = bytes;
            textureStats.Add(stat);
        }
        textureStats.Sort(delegate(TextureStat a, TextureStat b) { return b.Bytes.CompareTo(a.Bytes); });
        int texThreshold = EditorPrefs.GetInt(TextureSizeThresholdKey, 2048);
        for (int i = 0; i < textureStats.Count; i++)
        {
            Texture tex = textureStats[i].Tex;
            if (tex.width > texThreshold || tex.height > texThreshold)
            {
                AddIssue("大きいテクスチャ " + tex.width + "x" + tex.height +
                    " (" + (textureStats[i].Bytes / (1024f * 1024f)).ToString("F1") + " MB): " + tex.name, tex);
            }
            if (i < 20) _topTextures.Add(textureStats[i]);
        }

        long meshBytes = 0;
        foreach (Mesh mesh in uniqueMeshes)
        {
            meshBytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(mesh);
        }

        // 重複メッシュ（名前・ポリゴン数・頂点数が同じ別アセット）検出
        {
            Dictionary<string, Mesh> meshKeys = new Dictionary<string, Mesh>();
            foreach (Mesh mesh in uniqueMeshes)
            {
                long mTris;
                long mVerts;
                if (!meshTrisCache.TryGetValue(mesh, out mTris)) continue;
                if (!meshVertsCache.TryGetValue(mesh, out mVerts)) continue;
                string key = mesh.name + "|" + mTris + "|" + mVerts;
                Mesh first;
                if (meshKeys.TryGetValue(key, out first) && first != mesh)
                {
                    AddIssue("重複の可能性のあるメッシュ: " + mesh.name +
                        " (" + mTris.ToString("N0") + " tris)", mesh);
                }
                else
                {
                    meshKeys[key] = mesh;
                }
            }
        }

        int transparentMaterials = 0;
        foreach (Material mat in uniqueMaterials)
        {
            if (mat.renderQueue >= 3000) transparentMaterials++;
        }

        rendererStats.Sort(delegate(RendererStat a, RendererStat b) { return b.Tris.CompareTo(a.Tris); });
        for (int i = 0; i < rendererStats.Count && i < 30; i++)
        {
            _topRenderers.Add(rendererStats[i]);
        }

        if (descriptorCount == 0)
        {
            AddIssue("VRCAvatarDescriptor が見つかりません（対象がアバターのルートか確認）: " + target.name, target);
        }
        if (descriptorCount > 1)
        {
            AddIssue("VRCAvatarDescriptor が " + descriptorCount + " 個あります: " + target.name, target);
        }
        Vector3 scale = target.transform.localScale;
        if (Mathf.Abs(scale.x - 1f) > 0.001f || Mathf.Abs(scale.y - 1f) > 0.001f || Mathf.Abs(scale.z - 1f) > 0.001f)
        {
            AddIssue("ルートのScaleが1ではありません (" + scale.x.ToString("F2") + ", " +
                scale.y.ToString("F2") + ", " + scale.z.ToString("F2") + "): " + target.name, target);
        }

        // ---- 目安ランク推定（PC向けの目安しきい値。公式基準の完全再現ではない） ----
        double textureMb = textureBytes / (1024.0 * 1024.0);
        List<string> rankLines = new List<string>();
        int worst = 0;
        worst = Math.Max(worst, RankLine(rankLines, "ポリゴン数", trisTotal, "tris", 32000, 70000, 70000, 70000));
        worst = Math.Max(worst, RankLine(rankLines, "テクスチャ推定メモリ", (long)Math.Ceiling(textureMb), "MB", 40, 75, 110, 150));
        worst = Math.Max(worst, RankLine(rankLines, "SkinnedMeshRenderer数", skinnedRenderers, "個", 1, 2, 4, 8));
        worst = Math.Max(worst, RankLine(rankLines, "MeshRenderer数", meshRenderers, "個", 4, 8, 16, 32));
        worst = Math.Max(worst, RankLine(rankLines, "マテリアルスロット数", materialSlots, "個", 4, 8, 16, 32));
        worst = Math.Max(worst, RankLine(rankLines, "ボーン数（ユニーク）", uniqueBones.Count, "本", 75, 150, 256, 400));
        worst = Math.Max(worst, RankLine(rankLines, "PhysBone数", physBoneCount, "個", 4, 8, 16, 32));
        worst = Math.Max(worst, RankLine(rankLines, "PhysBone影響ボーン推定", physBoneAffectedEstimate, "本", 16, 64, 128, 256));
        worst = Math.Max(worst, RankLine(rankLines, "PhysBoneCollider数", physBoneColliderCount, "個", 4, 8, 16, 32));
        worst = Math.Max(worst, RankLine(rankLines, "Contact数", contactSenders + contactReceivers, "個", 16, 32, 64, 128));
        worst = Math.Max(worst, RankLine(rankLines, "ライト数", lights, "個", 0, 0, 0, 1));
        worst = Math.Max(worst, RankLine(rankLines, "AudioSource数", audioSources, "個", 0, 1, 4, 8));
        worst = Math.Max(worst, RankLine(rankLines, "ParticleSystem数", particleSystems, "個", 0, 4, 8, 16));
        string rankName = RankName(worst);

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("[要約] " + target.name + " / " +
            DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " / 目安ランク " + rankName +
            " / ポリゴン " + trisTotal.ToString("N0") + " tris" +
            " / マテリアルスロット " + materialSlots +
            " / テクスチャ推定 " + textureMb.ToString("F0") + " MB" +
            " / PhysBone " + physBoneCount +
            " / 気になる点 " + _issues.Count + " 件");
        sb.AppendLine("※目安ランクはPC向け目安しきい値による推定で、公式基準の完全再現ではありません。");
        sb.AppendLine("  ダウンロードサイズ・同期パラメータ等は未計測のため、実際のランクとずれる場合があります。");
        sb.AppendLine();
        sb.AppendLine("対象: " + GetPath(target.transform));
        sb.AppendLine("GameObject: " + objectCount.ToString("N0") + "（うち非アクティブ " + inactiveObjects.ToString("N0") + "）");
        sb.AppendLine("VRCAvatarDescriptor: " + descriptorCount + " / ModularAvatar系コンポーネント: " + modularAvatarCount);
        sb.AppendLine();
        sb.AppendLine("[描画]");
        sb.AppendLine("ポリゴン数 (tris, 合計): " + trisTotal.ToString("N0") +
            "（うちアクティブ " + trisActive.ToString("N0") + "）");
        sb.AppendLine("ポリゴン数 (アクティブかつ有効なRendererのみ): " +
            trisActiveEnabled.ToString("N0") +
            "（目安ランクは合計ベースのまま。トグルで出し分けする分との差を見る用）");
        sb.AppendLine("頂点数 (verts, 合計): " + vertsTotal.ToString("N0"));
        sb.AppendLine("SkinnedMeshRenderer: " + skinnedRenderers + " / MeshRenderer: " + meshRenderers +
            " / その他Renderer: " + otherRenderers);
        sb.AppendLine("ユニークメッシュ: " + uniqueMeshes.Count + " (推定 " + (meshBytes / (1024f * 1024f)).ToString("F1") + " MB)");
        sb.AppendLine("ユニークマテリアル: " + uniqueMaterials.Count + "（透明 " + transparentMaterials +
            "）/ マテリアルスロット: " + materialSlots + "（透明スロット " + transparentSlots +
            " / アクティブかつ有効な分 " + materialSlotsVisible + "）");
        sb.AppendLine("ユニークシェーダー: " + uniqueShaders.Count);
        sb.AppendLine("ユニークテクスチャ: " + uniqueTextures.Count + " (推定 " + textureMb.ToString("F1") + " MB)");
        sb.AppendLine("ボーン数（ユニーク）: " + uniqueBones.Count + " / ボーンスロット合計: " + boneSlots.ToString("N0"));
        sb.AppendLine("ブレンドシェイプ合計: " + blendShapesTotal.ToString("N0"));
        if (skinQualityBone4 > 0)
            sb.AppendLine("Skin Qualityが4 BonesのSkinnedMeshRenderer: " + skinQualityBone4 + " 件");
        if (nullBoneRefs > 0) sb.AppendLine("nullのボーン参照: " + nullBoneRefs + " 本（メッシュの変形が崩れる原因）");
        sb.AppendLine();
        sb.AppendLine("[揺れもの・接触]");
        sb.AppendLine("PhysBone: " + physBoneCount + " / 影響ボーン推定: " + physBoneAffectedEstimate.ToString("N0") +
            " / PhysBoneCollider: " + physBoneColliderCount + "（参照合計 " + physBoneColliderRefs + "）");
        sb.AppendLine("Contact: Sender " + contactSenders + " / Receiver " + contactReceivers);
        sb.AppendLine("Constraint系: " + constraintCount + " / Cloth: " + clothCount +
            " / Collider: " + colliderCount + " / Rigidbody: " + rigidbodyCount);
        if (dynamicBoneCount > 0) sb.AppendLine("DynamicBone系: " + dynamicBoneCount);
        sb.AppendLine();
        sb.AppendLine("[アニメーション・その他]");
        sb.AppendLine("Animator: " + animatorCount + " / レイヤー合計 " + animatorLayersTotal +
            "（最大 " + animatorLayersMax + "）/ パラメータ合計 " + animatorParamsTotal +
            "（最大 " + animatorParamsMax + "）");
        sb.AppendLine("Animator AlwaysAnimate: " + animatorAlways);
        sb.AppendLine("AudioSource: " + audioSources + "（うち2D " + audio2d +
            " / Clip未設定PlayOnAwake " + audioNoClipPlayOnAwake + "）");
        sb.AppendLine("ParticleSystem: " + particleSystems + "（最大粒子数合計 " + particleMaxTotal.ToString("N0") + " / Collision有効（放出中のみ） " + particleCollision +
            " / Noise " + particleNoise + " / Trails " + particleTrails +
            " / SubEmitters " + particleSubEmitters + "）");
        sb.AppendLine("ライト: " + lights + "（有効かつアクティブで影あり " + shadowLights + "）" +
            " / Camera: " + cameraCount + " / AudioListener: " + audioListenerCount);
        sb.AppendLine("Missing Script: " + missingScripts);
        sb.AppendLine();
        sb.AppendLine("[目安ランク内訳] 総合 " + rankName + " ※公式基準の完全再現ではありません");
        for (int i = 0; i < rankLines.Count; i++)
        {
            sb.AppendLine(rankLines[i]);
        }
        sb.AppendLine();
        sb.AppendLine("[目安メモ]");
        if (trisTotal > 70000) sb.AppendLine("- ポリゴン数が7万超。Top一覧の上位から削減・統合を検討");
        if (materialSlots > 16) sb.AppendLine("- マテリアルスロットが多い。マテリアル統合・アトラス化を検討");
        if (textureMb > 110) sb.AppendLine("- テクスチャ推定メモリが大きい。解像度と圧縮形式を確認");
        if (physBoneCount > 16) sb.AppendLine("- PhysBoneが多い。髪・服のチェーン統合を検討");
        if (contactSenders + contactReceivers > 64) sb.AppendLine("- Contactが多い。不要なSender/Receiverの整理を検討");
        if (lights > 0) sb.AppendLine("- アバター内のライトはランクと負荷の両面で不利。原則外す");
        if (cameraCount > 0) sb.AppendLine("- アバター内にCameraがある。意図した用途でなければ外す");
        if (audioListenerCount > 0) sb.AppendLine("- アバター内にAudioListenerがある。原則外す");
        if (missingScripts > 0) sb.AppendLine("- Missing Scriptがある。納品物にスクリプトが欠けていないか確認");
        if (nullBoneRefs > 0) sb.AppendLine("- nullのボーン参照がある。ボーンの削除・差し替えで参照が切れていないか確認");
        if (particleCollision > 0) sb.AppendLine("- Particle Collision有効なParticleSystemがある。アバターでは原則切る方向で確認");
        if (skinQualityBone4 > 0) sb.AppendLine("- Skin Qualityが4 Bonesのメッシュがある。見た目が変わらなければ2 Bones以下を検討");
        if (particleNoise > 0) sb.AppendLine("- Particle Noise有効なParticleSystemがある。粒子数が多いとCPU負荷が増える");
        if (modularAvatarCount > 0) sb.AppendLine("- ModularAvatar系あり。ビルド後の実数値はMA適用後に変わる場合があります");

        _report = sb.ToString();
        Repaint();
    }

    private void AddIssue(string label, UnityEngine.Object target)
    {
        if (_issues.Count >= 200) return;
        for (int i = 0; i < _issues.Count; i++)
        {
            if (_issues[i].Label == label) return;
        }
        Issue issue = new Issue();
        issue.Label = label;
        issue.Target = target;
        _issues.Add(issue);
    }

    private void AccumulateRenderer(
        Renderer renderer,
        Mesh mesh,
        bool active,
        HashSet<Mesh> uniqueMeshes,
        HashSet<Material> uniqueMaterials,
        HashSet<Shader> uniqueShaders,
        HashSet<Texture> uniqueTextures,
        Dictionary<Mesh, long> meshTrisCache,
        Dictionary<Mesh, long> meshVertsCache,
        List<RendererStat> rendererStats,
        ref int materialSlots,
        ref int transparentSlots,
        ref int materialSlotsVisible)
    {
        Material[] materials = renderer.sharedMaterials;
        materialSlots += materials.Length;
        if (active && renderer.enabled) materialSlotsVisible += materials.Length;
        for (int i = 0; i < materials.Length; i++)
        {
            Material mat = materials[i];
            if (mat == null)
            {
                AddIssue("マテリアルが未設定のスロット: " + renderer.name, renderer.gameObject);
                continue;
            }
            if (mat.renderQueue >= 3000) transparentSlots++;
            if (uniqueMaterials.Add(mat))
            {
                if (mat.shader != null) uniqueShaders.Add(mat.shader);
                string[] props = mat.GetTexturePropertyNames();
                for (int p = 0; p < props.Length; p++)
                {
                    Texture tex = mat.GetTexture(props[p]);
                    if (tex != null) uniqueTextures.Add(tex);
                }
            }
        }
        if (materials.Length > 4)
        {
            AddIssue("マテリアルスロット " + materials.Length + " 個: " + renderer.name, renderer.gameObject);
        }

        if (mesh == null) return;
        uniqueMeshes.Add(mesh);

        long tris;
        long verts;
        if (!meshTrisCache.TryGetValue(mesh, out tris))
        {
            tris = 0;
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                if (mesh.GetTopology(i) == MeshTopology.Triangles)
                {
                    tris += mesh.GetIndexCount(i) / 3;
                }
            }
            verts = mesh.vertexCount;
            meshTrisCache[mesh] = tris;
            meshVertsCache[mesh] = verts;
            int meshThreshold = EditorPrefs.GetInt(MeshTrisThresholdKey, 20000);
            if (tris > meshThreshold)
            {
                AddIssue("単体 " + tris.ToString("N0") + " tris のメッシュ: " + mesh.name, mesh);
            }
        }
        else
        {
            verts = meshVertsCache[mesh];
        }

        RendererStat stat = new RendererStat();
        stat.Renderer = renderer;
        stat.Tris = tris;
        stat.Verts = verts;
        stat.Active = active;
        stat.Enabled = renderer.enabled;
        rendererStats.Add(stat);
    }

    // ---- PhysBoneの影響ボーン推定（リフレクション。SDK型には依存しない） ----

    private static long EstimatePhysBoneAffected(Component physBone)
    {
        try
        {
            Transform root = GetTransformField(physBone, "rootTransform");
            if (root == null) root = physBone.transform;
            long count = CountTransforms(root);

            // ignoreTransforms 配下は影響外として差し引く（推定）
            object ignores = GetFieldValue(physBone, "ignoreTransforms");
            IEnumerable list = ignores as IEnumerable;
            if (list != null)
            {
                foreach (object item in list)
                {
                    Transform ignore = item as Transform;
                    if (ignore != null) count -= CountTransforms(ignore);
                }
            }
            if (count < 0) count = 0;
            return count;
        }
        catch (Exception)
        {
            return 1;
        }
    }

    private static long CountTransforms(Transform root)
    {
        long count = 0;
        Stack<Transform> stack = new Stack<Transform>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Transform t = stack.Pop();
            count++;
            for (int i = 0; i < t.childCount; i++)
            {
                stack.Push(t.GetChild(i));
            }
        }
        return count;
    }

    private static Transform GetTransformField(Component component, string fieldName)
    {
        object value = GetFieldValue(component, fieldName);
        return value as Transform;
    }

    private static long CountListField(Component component, string fieldName)
    {
        try
        {
            object value = GetFieldValue(component, fieldName);
            ICollection collection = value as ICollection;
            if (collection != null) return collection.Count;
        }
        catch (Exception)
        {
            // 数えられなければ0として扱う
        }
        return 0;
    }

    private static object GetFieldValue(Component component, string fieldName)
    {
        Type type = component.GetType();
        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        FieldInfo field = type.GetField(fieldName, flags);
        if (field != null) return field.GetValue(component);
        PropertyInfo property = type.GetProperty(fieldName, flags);
        if (property != null && property.CanRead) return property.GetValue(component, null);
        return null;
    }

    // ---- 目安ランク ----

    private static string RankName(int rank)
    {
        if (rank <= 0) return "Excellent";
        if (rank == 1) return "Good";
        if (rank == 2) return "Medium";
        if (rank == 3) return "Poor";
        return "Very Poor";
    }

    // しきい値は Excellent / Good / Medium / Poor の上限。超えたら Very Poor。
    private static int RankLine(List<string> lines, string label, long value, string unit,
        long excellent, long good, long medium, long poor)
    {
        int rank;
        if (value <= excellent) rank = 0;
        else if (value <= good) rank = 1;
        else if (value <= medium) rank = 2;
        else if (value <= poor) rank = 3;
        else rank = 4;
        lines.Add("- " + label + ": " + value.ToString("N0") + " " + unit + " → " + RankName(rank) +
            "（目安上限 E " + excellent.ToString("N0") + " / G " + good.ToString("N0") +
            " / M " + medium.ToString("N0") + " / P " + poor.ToString("N0") + "）");
        return rank;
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
    // マニフェスト(JSON): {"version":"1.1.0","url":"https://.../VRCAvatarLoadChecker.cs","sha256":"...","notes":"..."}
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
        request.SendWebRequest().completed += delegate(AsyncOperation operation)
        {
            if (request.result != UnityWebRequest.Result.Success)
            {
                string error = request.error;
                request.Dispose();
                _updateInProgress = false;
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

            string manifestText = request.downloadHandler.text;
            request.Dispose();
            _updateInProgress = false;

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

            if (manifest == null || string.IsNullOrEmpty(manifest.version) || string.IsNullOrEmpty(manifest.url))
            {
                _updateStatus = "マニフェストの形式が不正です。";
                Repaint();
                return;
            }

            Version latest;
            Version current;
            if (!Version.TryParse(manifest.version, out latest) ||
                !Version.TryParse(ToolVersion, out current))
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
            if (!autoApply &&
                !EditorUtility.DisplayDialog("更新があります",
                    "v" + ToolVersion + " → v" + manifest.version + "\n" + manifest.notes + "\n\n適用しますか？",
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
        _updateStatus = "v" + manifest.version + " をダウンロード中…"
            + (string.IsNullOrEmpty(manifest.notes) ? "" : "\n" + manifest.notes);
        Repaint();

        UnityWebRequest request = UnityWebRequest.Get(manifest.url);
        request.timeout = 60;
        request.SendWebRequest().completed += delegate(AsyncOperation operation)
        {
            if (request.result != UnityWebRequest.Result.Success)
            {
                _updateStatus = "ダウンロードに失敗: " + request.error;
                request.Dispose();
                _updateInProgress = false;
                Repaint();
                return;
            }

            byte[] bytes = request.downloadHandler.data;
            request.Dispose();
            _updateInProgress = false;
            if (bytes == null || bytes.Length == 0)
            {
                _updateStatus = "ダウンロード内容が空のため更新を中止しました。";
                Repaint();
                return;
            }

            // 中身が本当にこのツールの新版かを確認（誤配布・HTMLエラーページ対策）
            string text = Encoding.UTF8.GetString(bytes);
            if (!text.Contains("class VRCAvatarLoadChecker") ||
                !text.Contains("ToolVersion = \"" + manifest.version + "\""))
            {
                _updateStatus = "ダウンロード内容が想定と違うため更新を中止しました。";
                Repaint();
                return;
            }

            {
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
                _updateStatus = "v" + manifest.version + " に更新しました。再コンパイル後に反映されます。";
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
