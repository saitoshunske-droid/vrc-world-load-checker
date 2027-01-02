// VRCWorldLoadChecker.cs  v3.13.1
// VRChatワールドの負荷をシーン全体で集計し、重いオブジェクトを特定するためのEditor拡張。
// 使い方: Assets/Editor フォルダに入れて、メニュー Tools > Nautilus-II > World Load Checker
// Unity 2022.3 / VRChat SDK 3 (Worlds) 想定。SDKへの直接依存はない（型名で判定）。
//
// v3の改善点: 自動更新（マニフェスト照合+SHA256検証+自己置換+ロールバック）、メッシュ統計キャッシュ、
//  気になる点リスト（クリック選択・絞り込み・しきい値設定）、前回スキャンとの差分、Top一覧CSV保存、
//  Particle/Sprite/Terrain等の計上、重複メッシュ・Missing Script検出、影/透明の負荷推定、要約表示。
// v2の改善点:
//  - スキャンを1パス化（Transform走査1回 + コンポーネント判定を一括処理、LINQの多重走査を廃止）
//  - パス文字列はTop 30確定後にだけ生成（全Renderer分の文字列生成を回避）
//  - LODを考慮した「実際に描かれるポリゴン数」推定（LOD0のみ計上）
//  - 非アクティブオブジェクトを分けて集計
//  - ドローコール推定（マテリアルスロット数）、影キャスター数、透明マテリアル数
//  - テクスチャ／マテリアルの使用量ランキング（クリックで選択）
//  - ミラー・動画プレイヤー・ReflectionProbe・Terrain・Cloth・Joint 等の検出

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

public class VRCWorldLoadChecker : EditorWindow
{
    private struct RendererStat
    {
        public Renderer Renderer;
        public long Tris;
        public long Verts;
        public bool Active;
        public bool Enabled;
        public bool ShadowsOnly;
        public bool CastsShadow;
        public int Slots;
    }

    public const string ToolVersion = "3.13.1";
    private const string ManifestUrlKey = "VRCWorldLoadChecker.ManifestUrl";
    private const string DefaultManifestUrl =
        "https://raw.githubusercontent.com/saitoshunske-droid/vrc-world-load-checker/main/manifest.json";
    private const string AutoApplyKey = "VRCWorldLoadChecker.AutoApply";
    private const string LastCheckKey = "VRCWorldLoadChecker.LastCheckUtc";

    [Serializable]
    private class UpdateManifest
    {
        public string version;
        public string url;
        public string sha256;
        public string notes;
    }

    private Vector2 _scroll;
    private string _filter = "";
    private bool _selectedOnly;
    private bool _showTop = true, _showIssues = true, _showTextures = true, _showMaterials = true;
    private const string MeshTrisThresholdKey = "VRCWorldLoadChecker.MeshTrisThreshold";
    private const string TextureSizeThresholdKey = "VRCWorldLoadChecker.TextureSizeThreshold";
    private bool MatchesFilter(string label) =>
        string.IsNullOrEmpty(_filter) ||
        label.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0;
    private string _updateStatus = "";
    private string _exportStatus = "";
    private int _updateRetryCount;
    private bool _updateInProgress;
    private long _prevVisibleTris = -1;
    private long _prevDrawCalls = -1;
    private readonly List<(string label, UnityEngine.Object target)> _issues =
        new List<(string, UnityEngine.Object)>();
    private string _report = "";
    private readonly List<RendererStat> _topRenderers = new List<RendererStat>();
    private readonly List<(Texture tex, long bytes)> _topTextures = new List<(Texture, long)>();
    private readonly List<(Material mat, int slots)> _topMaterials = new List<(Material, int)>();

    [MenuItem("Tools/Nautilus-II/World Load Checker")]
    public static void Open()
    {
        GetWindow<VRCWorldLoadChecker>("World Load Checker");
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
        CheckForUpdate(silent: true);
    }

    private void OnGUI()
    {
        EditorGUILayout.LabelField($"ワールド負荷チェック  v{ToolVersion}  by NautilusⅡ", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(
            "開いているシーン全体を集計します。SDKのパフォーマンスランクが「合計」なのに対して、" +
            "こちらは「どのオブジェクトが重いか」を特定するためのものです。",
            MessageType.Info);

        _selectedOnly = EditorGUILayout.Toggle("選択オブジェクト配下のみ", _selectedOnly);
        if (GUILayout.Button("シーンをスキャン", GUILayout.Height(28)))
        {
            Scan();
        }

        if (!string.IsNullOrEmpty(_report) && GUILayout.Button("要約だけコピー"))
        {
            string[] lines = _report.Split('\n');
            int take = Math.Min(5, lines.Length);
            EditorGUIUtility.systemCopyBuffer = string.Join("\n", lines, 0, take);
        }
        if (!string.IsNullOrEmpty(_report) && GUILayout.Button("レポートをコピー"))
        {
            EditorGUIUtility.systemCopyBuffer = _report;
        }
        if (!string.IsNullOrEmpty(_report) && GUILayout.Button("レポートをファイル保存"))
        {
            ExportReport();
        }
        if (_topRenderers.Count > 0 && GUILayout.Button("Top一覧をCSV保存"))
        {
            ExportCsv();
        }
        if (_issues.Count > 0 && GUILayout.Button("気になる点をCSV保存"))
        {
            ExportIssuesCsv();
        }
        if (!string.IsNullOrEmpty(_exportStatus))
        {
            EditorGUILayout.HelpBox(_exportStatus, MessageType.Info);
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
            CheckForUpdate(silent: false);
        }
        if (GUILayout.Button("前バージョンに戻す (.bak.txt)"))
        {
            Rollback();
        }
        if (!string.IsNullOrEmpty(_updateStatus))
        {
            EditorGUILayout.HelpBox(_updateStatus, MessageType.Info);
        }

        _filter = EditorGUILayout.TextField("一覧の絞り込み", _filter);
        int meshTh = EditorPrefs.GetInt(MeshTrisThresholdKey, 50000);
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
            if (_showTop) {
            foreach (var entry in _topRenderers)
            {
                if (entry.Renderer == null) continue;
                string label = GetPath(entry.Renderer.transform) + $"  [{entry.Slots} slots]" + (entry.Active ? "" : "  [非アクティブ]") + (entry.Enabled ? "" : "  [無効]");
                if (!MatchesFilter(label)) continue;
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField($"{entry.Tris:N0} tris", GUILayout.Width(110));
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
            _showIssues = EditorGUILayout.Foldout(_showIssues, $"気になる点 {_issues.Count} 件（クリックで選択）", true);
            if (_showIssues) {
            if (!string.IsNullOrEmpty(_filter))
            {
                int matchedIssues = 0;
                foreach (var (issueLabel, _) in _issues)
                {
                    if (MatchesFilter(issueLabel)) matchedIssues++;
                }
                EditorGUILayout.LabelField($"絞り込み一致: {matchedIssues:N0} 件 / 全 {_issues.Count:N0} 件");
            }
            foreach (var (label, target) in _issues)
            {
                if (!MatchesFilter(label)) continue;
                if (GUILayout.Button(label, EditorStyles.linkLabel) && target != null)
                {
                    Selection.activeObject = target;
                    EditorGUIUtility.PingObject(target);
                }
            }
            }
        }

        if (_topTextures.Count > 0)
        {
            EditorGUILayout.Space();
            _showTextures = EditorGUILayout.Foldout(_showTextures, "メモリの大きいテクスチャ Top 20（クリックで選択）", true);
            if (_showTextures) {
            foreach (var (tex, bytes) in _topTextures)
            {
                if (tex == null || !MatchesFilter(tex.name)) continue;
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField($"{bytes / (1024f * 1024f):F1} MB", GUILayout.Width(110));
                if (GUILayout.Button($"{tex.name}  ({tex.width}x{tex.height})", EditorStyles.linkLabel))
                {
                    Selection.activeObject = tex;
                    EditorGUIUtility.PingObject(tex);
                }
                EditorGUILayout.EndHorizontal();
            }
            }
        }

        if (_topMaterials.Count > 0)
        {
            EditorGUILayout.Space();
            _showMaterials = EditorGUILayout.Foldout(_showMaterials, "使用スロットの多いマテリアル Top 20（クリックで選択）", true);
            if (_showMaterials) {
            foreach (var (mat, slots) in _topMaterials)
            {
                if (mat == null || !MatchesFilter(mat.name)) continue;
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField($"{slots} slots", GUILayout.Width(110));
                if (GUILayout.Button(mat.name, EditorStyles.linkLabel))
                {
                    Selection.activeObject = mat;
                    EditorGUIUtility.PingObject(mat);
                }
                EditorGUILayout.EndHorizontal();
            }
            }
        }

        EditorGUILayout.EndScrollView();
    }

    private void Scan()
    {
        if (_prevVisibleTris < 0)
        {
            if (!long.TryParse(EditorPrefs.GetString("VRCWorldLoadChecker.PrevTris", "-1"), out _prevVisibleTris))
                _prevVisibleTris = -1;
            if (!long.TryParse(EditorPrefs.GetString("VRCWorldLoadChecker.PrevDrawCalls", "-1"), out _prevDrawCalls))
                _prevDrawCalls = -1;
        }
        Scene scene = EditorSceneManager.GetActiveScene();
        GameObject[] roots = scene.GetRootGameObjects();
        if (_selectedOnly && Selection.gameObjects != null && Selection.gameObjects.Length > 0)
        {
            // 親子を両方選択していると二重に数えるので、祖先が選択済みのものは外す
            var selected = new List<GameObject>(Selection.gameObjects);
            selected.RemoveAll(go => go == null);
            selected.RemoveAll(go =>
            {
                Transform parent = go.transform.parent;
                while (parent != null)
                {
                    if (selected.Contains(parent.gameObject)) return true;
                    parent = parent.parent;
                }
                return false;
            });
            if (selected.Count > 0) roots = selected.ToArray();
        }

        // 集計用
        int objectCount = 0, inactiveObjects = 0;
        int meshRenderers = 0, skinnedRenderers = 0, otherRenderers = 0;
        int particleRenderers = 0, spriteRenderers = 0, trailRenderers = 0, lineRenderers = 0;
        long particleTrisEstimate = 0;
        long terrainTrees = 0; int terrainHeightmapMax = 0;
        int lights = 0, realtimeLights = 0, mixedLights = 0, bakedLights = 0, shadowLights = 0;
        int lightsEnabled = 0, realtimeLightsEnabled = 0, shadowLightsEnabled = 0;
        int colliders = 0, meshColliders = 0, nonConvexMeshColliders = 0, triggerColliders = 0;
        int rigidbodies = 0, particles = 0, audioSources = 0, animators = 0, canvases = 0;
        int udonCount = 0, mirrors = 0, videoPlayers = 0, reflectionProbes = 0, realtimeProbes = 0;
        int terrains = 0, cloths = 0, joints = 0, lodGroups = 0;
        int audio2d = 0, audioPlayOnAwake = 0, canvasWorld = 0, canvasOverlay = 0, animatorAlways = 0;
        int missingScripts = 0, graphicRaycasters = 0;
        int postProcessVolumes = 0, pickups = 0, stations = 0, lightProbeGroups = 0, occlusionPortals = 0;
        int shadowCasters = 0, batchingStaticRenderers = 0, disabledRenderers = 0;
        int particleCollision = 0, animatorNoController = 0, probeMaxResolution = 0;
        int particleNoise = 0, particleTrails = 0, particleSubEmitters = 0;
        int audioNoClipPlayOnAwake = 0, enabledCameras = 0, directionalRealtimeEnabled = 0;
        int rigidbodyNonKinematic = 0;
        int rigidbodyContinuous = 0;
        int shadowHighResLights = 0, heavyConvexMeshColliders = 0;
        long particleMaxTotal = 0;
        long skinnedBones = 0, blendShapes = 0;
        long drawCallEstimate = 0;
        long shadowCasterTris = 0, transparentSlots = 0;

        var uniqueMeshes = new HashSet<Mesh>();
        var uniqueMaterials = new HashSet<Material>();
        var uniqueShaders = new HashSet<Shader>();
        var uniqueTextures = new HashSet<Texture>();
        var uniqueAudioClips = new HashSet<AudioClip>();
        var materialSlots = new Dictionary<Material, int>();
        var rendererStats = new List<RendererStat>();
        var drawCallEntries = new List<(Renderer renderer, int slots)>();
        var meshCache = new Dictionary<Mesh, (long tris, long verts)>();
        _issues.Clear();
        var lod0Renderers = new HashSet<Renderer>();
        var lodOtherRenderers = new HashSet<Renderer>();

        var componentBuffer = new List<Component>(16);
        var stack = new Stack<Transform>();
        for (int i = roots.Length - 1; i >= 0; i--)
        {
            stack.Push(roots[i].transform);
        }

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
            MeshRenderer pendingMeshRenderer = null;
            foreach (Component c in componentBuffer)
            {
                if (c is MeshFilter mf) meshFilter = mf;
                else if (c is MeshRenderer mr0) pendingMeshRenderer = mr0;
            }
            if (pendingMeshRenderer != null)
            {
                meshRenderers++;
                AccumulateRenderer(pendingMeshRenderer,
                    meshFilter != null ? meshFilter.sharedMesh : null, active,
                    uniqueMeshes, uniqueMaterials, uniqueShaders, uniqueTextures,
                    materialSlots, rendererStats, meshCache, _issues, drawCallEntries,
                    ref shadowCasters, ref batchingStaticRenderers, ref transparentSlots, ref disabledRenderers);
            }

            foreach (Component c in componentBuffer)
            {
                if (c == null)
                {
                    missingScripts++;
                    if (active && _issues.Count < 200)
                        _issues.Add(($"Missing Script: {go.name}", go));
                    continue;
                }

                switch (c)
                {
                    case MeshRenderer _:
                        break; // 上で処理済み
                    case MeshFilter _:
                        break;
                    case SkinnedMeshRenderer smr:
                    {
                        skinnedRenderers++;
                        skinnedBones += smr.bones != null ? smr.bones.Length : 0;
                        if (smr.sharedMesh != null) blendShapes += smr.sharedMesh.blendShapeCount;
                        AccumulateRenderer(smr, smr.sharedMesh, active,
                            uniqueMeshes, uniqueMaterials, uniqueShaders, uniqueTextures,
                            materialSlots, rendererStats, meshCache, _issues, drawCallEntries,
                            ref shadowCasters, ref batchingStaticRenderers, ref transparentSlots, ref disabledRenderers);
                        break;
                    }
                    case Renderer genericRenderer:
                    {
                        // Mesh/Skinned以外のRenderer（Particle/Sprite/Trail/Line等）も描画負荷として計上
                        otherRenderers++;
                        long estTris = 0;
                        string rtype = genericRenderer.GetType().Name;
                        if (rtype == "ParticleSystemRenderer")
                        {
                            particleRenderers++;
                            var psys = go.GetComponent<ParticleSystem>();
                            if (psys != null && active && genericRenderer.enabled)
                                estTris = (long)psys.main.maxParticles * 2;
                            particleTrisEstimate += estTris;
                        }
                        else if (genericRenderer is SpriteRenderer sprite)
                        {
                            spriteRenderers++;
                            if (sprite.sprite != null) estTris = sprite.sprite.triangles.Length / 3;
                        }
                        else if (rtype == "TrailRenderer") trailRenderers++;
                        else if (rtype == "LineRenderer") lineRenderers++;
                        AccumulateRenderer(genericRenderer, null, active,
                            uniqueMeshes, uniqueMaterials, uniqueShaders, uniqueTextures,
                            materialSlots, rendererStats, meshCache, _issues, drawCallEntries,
                            ref shadowCasters, ref batchingStaticRenderers, ref transparentSlots, ref disabledRenderers);
                        if (estTris > 0)
                        {
                            rendererStats.Add(new RendererStat
                            {
                                Renderer = genericRenderer,
                                Tris = estTris,
                                Verts = estTris * 2,
                                Active = active,
                                Enabled = genericRenderer.enabled,
                                ShadowsOnly = genericRenderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly,
                                CastsShadow = genericRenderer.shadowCastingMode != ShadowCastingMode.Off,
                                Slots = genericRenderer.sharedMaterials.Length,
                            });
                        }
                        break;
                    }
                    case Light light:
                    {
                        lights++;
                        // 無効化されたライトは点灯しないので、問題候補とグレード判定からは外す
                        bool lightOn = active && light.enabled;
                        if (lightOn) lightsEnabled++;
                        if (lightOn && light.type == LightType.Directional &&
                            light.lightmapBakeType == LightmapBakeType.Realtime)
                            directionalRealtimeEnabled++;
                        if (light.lightmapBakeType == LightmapBakeType.Realtime)
                        {
                            realtimeLights++;
                            if (lightOn) realtimeLightsEnabled++;
                        }
                        else if (light.lightmapBakeType == LightmapBakeType.Mixed) mixedLights++;
                        else bakedLights++;
                        if (lightOn && (light.type == LightType.Point || light.type == LightType.Spot)
                            && light.range > 100f && _issues.Count < 200)
                        {
                            _issues.Add(($"Rangeが大きいライト ({light.range:F0}m): {light.name}", light.gameObject));
                        }
                        if (light.shadows != LightShadows.None)
                        {
                            shadowLights++;
                            if (lightOn) shadowLightsEnabled++;
                            if (lightOn && light.lightmapBakeType == LightmapBakeType.Realtime && _issues.Count < 200)
                            {
                                _issues.Add(($"影ありRealtimeライト: {light.name}", light.gameObject));
                            }
                            // shadowCustomResolutionは0で品質設定任せ。明示指定が大きいと影描画が重くなる
                            if (lightOn && light.shadowCustomResolution >= 2048)
                            {
                                shadowHighResLights++;
                                if (_issues.Count < 200)
                                    _issues.Add(($"影解像度が大きいライト ({light.shadowCustomResolution}px): {light.name}", light.gameObject));
                            }
                        }
                        break;
                    }
                    case Collider col:
                        colliders++;
                        if (col.isTrigger) triggerColliders++;
                        if (col is MeshCollider mc)
                        {
                            meshColliders++;
                            if (!mc.convex)
                            {
                                nonConvexMeshColliders++;
                                if (active && col.enabled && _issues.Count < 200)
                                {
                                    _issues.Add(($"非Convex MeshCollider: {mc.name}", mc.gameObject));
                                }
                            }
                            else if (active && col.enabled && mc.sharedMesh != null)
                            {
                                // Convexでも元のメッシュが重いと衝突判定のコストが上がる
                                long colliderTris = 0;
                                for (int si = 0; si < mc.sharedMesh.subMeshCount; si++)
                                {
                                    if (mc.sharedMesh.GetTopology(si) == MeshTopology.Triangles)
                                        colliderTris += mc.sharedMesh.GetIndexCount(si) / 3;
                                }
                                if (colliderTris > 10000)
                                {
                                    heavyConvexMeshColliders++;
                                    if (_issues.Count < 200)
                                        _issues.Add(($"Convexでもメッシュが重いMeshCollider ({colliderTris:N0} tris): {mc.name}", mc.gameObject));
                                }
                            }
                        }
                        break;
                    case Rigidbody rb:
                        rigidbodies++;
                        // Continuous系はすり抜け防止の代わりに物理演算が重くなる
                        if (active && !rb.isKinematic &&
                            rb.collisionDetectionMode != CollisionDetectionMode.Discrete)
                        {
                            rigidbodyContinuous++;
                            if (_issues.Count < 200)
                                _issues.Add(($"Continuous系の衝突判定Rigidbody ({rb.collisionDetectionMode}): {rb.name}", rb.gameObject));
                        }
                        // 非アクティブなRigidbodyは物理演算されないので、負荷判定の対象から外す
                        if (active && !rb.isKinematic) rigidbodyNonKinematic++;
                        break;
                    case ParticleSystem ps:
                    {
                        particles++;
                        // Emissionが無効・非アクティブなら粒子が出ない（スクリプトからのEmitは対象外）ので
                        // 問題候補と最大粒子数の合計には入れない
                        bool emitting = active && ps.emission.enabled;
                        if (emitting) particleMaxTotal += ps.main.maxParticles;
                        if (emitting && ps.noise.enabled) particleNoise++;
                        if (emitting && ps.trails.enabled) particleTrails++;
                        if (emitting && ps.subEmitters.enabled) particleSubEmitters++;
                        if (active && emitting && _issues.Count < 200 &&
                            (ps.noise.enabled || ps.trails.enabled || ps.subEmitters.enabled))
                        {
                            string modules = "";
                            if (ps.noise.enabled) modules += "Noise ";
                            if (ps.trails.enabled) modules += "Trails ";
                            if (ps.subEmitters.enabled) modules += "SubEmitters ";
                            _issues.Add(($"重いParticleモジュール有効 ({modules.Trim()}): {ps.name}", ps.gameObject));
                        }
                        if (emitting && ps.collision.enabled)
                        {
                            particleCollision++;
                            if (active && _issues.Count < 200)
                            {
                                _issues.Add(($"Particle Collision有効（衝突判定が重い）: {ps.name}", ps.gameObject));
                            }
                        }
                        if (active && emitting && ps.main.maxParticles > 1000 && _issues.Count < 200)
                        {
                            _issues.Add(($"最大粒子数 {ps.main.maxParticles:N0}: {ps.name}", ps.gameObject));
                        }
                        break;
                    }
                    case AudioSource audio:
                        audioSources++;
                        if (audio.clip != null) uniqueAudioClips.Add(audio.clip);
                        if (active && audio.enabled && audio.spatialBlend < 0.01f) audio2d++;
                        if (active && audio.enabled && audio.playOnAwake) audioPlayOnAwake++;
                        if (active && audio.enabled && audio.playOnAwake && audio.clip == null)
                        {
                            audioNoClipPlayOnAwake++;
                            if (active && _issues.Count < 200)
                                _issues.Add(($"PlayOnAwakeなのにAudioClipが未設定: {audio.name}", audio.gameObject));
                        }
                        break;
                    case Camera cam:
                        if (active && cam.enabled)
                        {
                            enabledCameras++;
                            if (enabledCameras > 1 && _issues.Count < 200)
                                _issues.Add(($"有効なCameraが複数あります（RenderTexture用途など意図的な場合は問題なし）: {cam.name}", cam.gameObject));
                        }
                        break;
                    case Animator animator:
                        animators++;
                        if (active && animator.enabled &&
                            animator.cullingMode == AnimatorCullingMode.AlwaysAnimate) animatorAlways++;
                        if (active && animator.enabled && animator.runtimeAnimatorController == null)
                        {
                            animatorNoController++;
                            if (active && _issues.Count < 200)
                            {
                                _issues.Add(($"AnimatorControllerが未設定のAnimator: {animator.name}", animator.gameObject));
                            }
                        }
                        break;
                    case Canvas canvas:
                        canvases++;
                        if (canvas.renderMode == RenderMode.WorldSpace) canvasWorld++;
                        else if (canvas.renderMode == RenderMode.ScreenSpaceOverlay) canvasOverlay++;
                        if (canvas.enabled && canvas.renderMode == RenderMode.ScreenSpaceOverlay && active && _issues.Count < 200)
                        {
                            _issues.Add(($"ScreenSpaceOverlay Canvas（VRでは表示されない）: {canvas.name}", canvas.gameObject));
                        }
                        break;
                    case LODGroup lodGroup:
                    {
                        lodGroups++;
                        LOD[] lods = lodGroup.GetLODs();
                        for (int li = 0; li < lods.Length; li++)
                        {
                            foreach (Renderer r in lods[li].renderers)
                            {
                                if (r == null) continue;
                                if (li == 0) lod0Renderers.Add(r);
                                else lodOtherRenderers.Add(r);
                            }
                        }
                        break;
                    }
                    case ReflectionProbe probe:
                    {
                        reflectionProbes++;
                        // 無効化されたProbeは描かれないので、解像度・Realtimeの判定からは外す
                        if (probe.enabled)
                            probeMaxResolution = Math.Max(probeMaxResolution, probe.resolution);
                        if (active && probe.enabled && probe.resolution >= 1024 && _issues.Count < 200)
                        {
                            _issues.Add(($"解像度が大きいReflectionProbe ({probe.resolution}px): {probe.name}", probe.gameObject));
                        }
                        if (probe.enabled && probe.mode == ReflectionProbeMode.Realtime)
                        {
                            realtimeProbes++;
                            if (active && _issues.Count < 200)
                                _issues.Add(($"Realtime ReflectionProbe: {probe.name}", probe.gameObject));
                        }
                        break;
                    }
                    case Terrain terrain:
                        terrains++;
                        if (terrain.terrainData != null)
                        {
                            terrainTrees += terrain.terrainData.treeInstanceCount;
                            terrainHeightmapMax = Math.Max(terrainHeightmapMax,
                                terrain.terrainData.heightmapResolution);
                        }
                        break;
                    case Cloth _:
                        cloths++;
                        break;
                    case Joint _:
                        joints++;
                        break;
                    default:
                    {
                        // SDK型には依存せず型名で判定
                        string typeName = c.GetType().Name;
                        if (typeName == "UdonBehaviour") udonCount++;
                        else if (typeName == "GraphicRaycaster") graphicRaycasters++;
                        else if (typeName == "VRCMirrorReflection") mirrors++;
                        else if (typeName.Contains("VideoPlayer")) videoPlayers++;
                        else if (typeName == "PostProcessVolume" || typeName == "Volume") postProcessVolumes++;
                        else if (typeName == "VRC_Pickup") pickups++;
                        else if (typeName == "VRC_Station") stations++;
                        else if (typeName == "LightProbeGroup") lightProbeGroups++;
                        else if (typeName == "OcclusionPortal" || typeName == "OcclusionArea") occlusionPortals++;
                        break;
                    }
                }
            }
        }

        // ドローコール推定はLOD0（とLOD外）だけを数える。LOD1以降はLOD0と同時には描かれないため、
        // 全Renderer分を足すと二重計上になる。ShadowsOnlyはAccumulate側で除外済み。
        foreach (var entry in drawCallEntries)
        {
            if (entry.renderer == null) continue;
            if (lodOtherRenderers.Contains(entry.renderer) &&
                !lod0Renderers.Contains(entry.renderer)) continue;
            drawCallEstimate += entry.slots;
        }

        // ポリゴン集計（LOD考慮・アクティブ分離）
        long trisActive = 0, trisInactive = 0, trisVisibleEstimate = 0;
        long vertsActive = 0;
        foreach (var stat in rendererStats)
        {
            if (!stat.Active)
            {
                trisInactive += stat.Tris;
                continue;
            }
            trisActive += stat.Tris;
            vertsActive += stat.Verts;
            // 影描画のtrisもLOD0（とLOD外）だけを数える。LOD1以降まで足すと二重計上になる。
            // Particle/Sprite等の推定trisは従来どおり影分には入れない
            if (stat.Enabled && stat.CastsShadow &&
                (stat.Renderer is MeshRenderer || stat.Renderer is SkinnedMeshRenderer) &&
                (!lodOtherRenderers.Contains(stat.Renderer) || lod0Renderers.Contains(stat.Renderer)))
            {
                shadowCasterTris += stat.Tris;
            }
            // LOD配下はLOD0だけが近距離で描かれる想定。LOD外は常時描画として計上。
            // 無効化されたRendererは描かれないので近距離推定から外す
            if (stat.Enabled && !stat.ShadowsOnly &&
                (!lodOtherRenderers.Contains(stat.Renderer) || lod0Renderers.Contains(stat.Renderer)))
            {
                trisVisibleEstimate += stat.Tris;
            }
        }

        long textureBytes = 0;
        var textureSizes = new List<(Texture, long)>(uniqueTextures.Count);
        foreach (Texture tex in uniqueTextures)
        {
            long bytes = UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(tex);
            textureBytes += bytes;
            textureSizes.Add((tex, bytes));
        }

        long meshBytes = 0;
        foreach (Mesh mesh in uniqueMeshes)
        {
            meshBytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(mesh);
        }

        long audioBytes = 0;
        float audioSeconds = 0f;
        foreach (AudioClip clip in uniqueAudioClips)
        {
            audioBytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(clip);
            audioSeconds += clip.length;
        }

        int transparentMaterials = 0, instancingMaterials = 0;
        foreach (Material mat in uniqueMaterials)
        {
            if (mat.renderQueue >= 3000) transparentMaterials++;
            if (mat.enableInstancing) instancingMaterials++;
        }

        {
            var seen = new HashSet<string>();
            _issues.RemoveAll(i => !seen.Add(i.label));
        }

        // ランキング確定（ここで初めて並べ替え。パス文字列は表示時に生成）
        rendererStats.Sort((a, b) => b.Tris.CompareTo(a.Tris));
        _topRenderers.Clear();
        for (int i = 0; i < rendererStats.Count && i < 30; i++)
        {
            _topRenderers.Add(rendererStats[i]);
        }

        textureSizes.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        foreach (var (tex, bytes) in textureSizes)
        {
            int texThreshold = EditorPrefs.GetInt(TextureSizeThresholdKey, 2048);
            if ((tex.width > texThreshold || tex.height > texThreshold) && _issues.Count < 200)
            {
                _issues.Add(($"大きいテクスチャ {tex.width}x{tex.height} ({bytes / (1024f * 1024f):F1} MB): {tex.name}", tex));
            }
        }
        _topTextures.Clear();
        for (int i = 0; i < textureSizes.Count && i < 20; i++)
        {
            _topTextures.Add(textureSizes[i]);
        }

        var materialRanking = new List<(Material, int)>(materialSlots.Count);
        foreach (var pair in materialSlots)
        {
            materialRanking.Add((pair.Key, pair.Value));
        }
        materialRanking.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        _topMaterials.Clear();
        for (int i = 0; i < materialRanking.Count && i < 20; i++)
        {
            _topMaterials.Add(materialRanking[i]);
        }

        // 重複メッシュ（名前・ポリゴン数・頂点数が同じ別アセット）検出
        int duplicateMeshGroups = 0;
        {
            var meshKeys = new Dictionary<string, Mesh>();
            foreach (Mesh mesh in uniqueMeshes)
            {
                if (!meshCache.TryGetValue(mesh, out var st)) continue;
                string key = mesh.name + "|" + st.tris + "|" + st.verts;
                if (meshKeys.TryGetValue(key, out Mesh first) && first != mesh)
                {
                    duplicateMeshGroups++;
                    if (_issues.Count < 200)
                        _issues.Add(($"重複の可能性のあるメッシュ: {mesh.name} ({st.tris:N0} tris)", mesh));
                }
                else meshKeys[key] = mesh;
            }
        }

        // ライトマップ
        int lightmapCount = 0; long lightmapBytes = 0; int lightmapMaxSize = 0;
        if (LightmapSettings.lightmaps != null)
        {
            foreach (var lm in LightmapSettings.lightmaps)
            {
                if (lm.lightmapColor == null) continue;
                lightmapCount++;
                lightmapBytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(lm.lightmapColor);
                lightmapMaxSize = Math.Max(lightmapMaxSize, lm.lightmapColor.width);
            }
        }

        string scopeLabel = _selectedOnly ? "選択オブジェクト配下" : "シーン全体";
        var sb = new StringBuilder();
        sb.AppendLine($"[要約] {scene.name} / {DateTime.Now:yyyy-MM-dd HH:mm} / 対象: {scopeLabel}");
        sb.AppendLine($"近距離ポリゴン {trisVisibleEstimate:N0} / ドローコール推定 {drawCallEstimate:N0} / テクスチャ推定 {textureBytes / (1024f * 1024f):F0} MB / 気になる点 {_issues.Count} 件");
        long assetBytesTotal = meshBytes + textureBytes + audioBytes + lightmapBytes;
        sb.AppendLine($"アセット推定メモリ合計 {assetBytesTotal / (1024f * 1024f):F0} MB（メッシュ {meshBytes / (1024f * 1024f):F0} / テクスチャ {textureBytes / (1024f * 1024f):F0} / 音声 {audioBytes / (1024f * 1024f):F0} / ライトマップ {lightmapBytes / (1024f * 1024f):F0}）※ダウンロードサイズとは別");
        sb.AppendLine("負荷グレード目安: " + EstimateGrade(trisVisibleEstimate, drawCallEstimate, textureBytes, realtimeLightsEnabled, shadowLightsEnabled));
        sb.AppendLine($"影キャスター {shadowCasters:N0} 件 ({shadowCasterTris:N0} tris を影描画でもう一度) / 透明スロット {transparentSlots:N0}");
        sb.AppendLine();
        sb.AppendLine($"シーン: {scene.name}");
        sb.AppendLine($"GameObject: {objectCount:N0}（うち非アクティブ {inactiveObjects:N0}）");
        sb.AppendLine();
        sb.AppendLine("[描画]");
        sb.AppendLine($"ポリゴン数 (tris, アクティブ合計): {trisActive:N0}");
        sb.AppendLine($"ポリゴン数 (LOD0推定・近距離): {trisVisibleEstimate:N0}");
        sb.AppendLine($"ポリゴン数 (非アクティブ): {trisInactive:N0}");
        sb.AppendLine($"頂点数 (verts, アクティブ): {vertsActive:N0}");
        sb.AppendLine($"ドローコール推定 (マテリアルスロット、LOD1以降・ShadowsOnly除外): {drawCallEstimate:N0}");
        sb.AppendLine($"MeshRenderer: {meshRenderers:N0} / SkinnedMeshRenderer: {skinnedRenderers:N0} / その他Renderer: {otherRenderers:N0}");
        if (disabledRenderers > 0) sb.AppendLine($"無効化されたRenderer: {disabledRenderers:N0}（ドローコール・影・近距離ポリゴン推定から除外）");
        if (otherRenderers > 0) sb.AppendLine($"  内訳: Particle {particleRenderers}（最大粒子ベース推定 {particleTrisEstimate:N0} tris）/ Sprite {spriteRenderers} / Trail {trailRenderers} / Line {lineRenderers}");
        sb.AppendLine($"影キャスター: {shadowCasters:N0} / Batching Static: {batchingStaticRenderers:N0}");
        sb.AppendLine($"LODGroup: {lodGroups:N0}");
        sb.AppendLine($"ユニークメッシュ: {uniqueMeshes.Count:N0} (推定 {meshBytes / (1024f * 1024f):F1} MB)");
        sb.AppendLine($"ユニークマテリアル: {uniqueMaterials.Count:N0}（透明 {transparentMaterials} / GPU Instancing有効 {instancingMaterials}）");
        sb.AppendLine($"ユニークシェーダー: {uniqueShaders.Count:N0}");
        if (duplicateMeshGroups > 0) sb.AppendLine($"重複の可能性のあるメッシュ: {duplicateMeshGroups} 件");
        if (lightmapCount > 0) sb.AppendLine($"ライトマップ: {lightmapCount} 枚 (推定 {lightmapBytes / (1024f * 1024f):F1} MB / 最大 {lightmapMaxSize}px)");
        sb.AppendLine($"ユニークテクスチャ: {uniqueTextures.Count:N0} (推定 {textureBytes / (1024f * 1024f):F1} MB)");
        if (skinnedRenderers > 0)
        {
            sb.AppendLine($"Skinnedボーン合計: {skinnedBones:N0} / ブレンドシェイプ合計: {blendShapes:N0}");
        }
        sb.AppendLine();
        sb.AppendLine("[ライト・反射]");
        sb.AppendLine($"ライト合計 {lights}（有効かつアクティブ {lightsEnabled}） (Realtime {realtimeLights} / Mixed {mixedLights} / Baked {bakedLights})");
        sb.AppendLine($"影ありライト: {shadowLights}（有効かつアクティブ {shadowLightsEnabled}）");
        if (shadowHighResLights > 0) sb.AppendLine($"影解像度2048px以上のライト: {shadowHighResLights}");
        sb.AppendLine($"ReflectionProbe: {reflectionProbes}（うち有効なRealtime {realtimeProbes} / 有効分の最大解像度 {probeMaxResolution}px）");
        sb.AppendLine();
        sb.AppendLine("[物理・その他]");
        sb.AppendLine($"Collider: {colliders:N0} (MeshCollider {meshColliders} / 非Convex {nonConvexMeshColliders} / Trigger {triggerColliders})");
        if (heavyConvexMeshColliders > 0) sb.AppendLine($"Convexでもメッシュが重いMeshCollider (10000 tris超): {heavyConvexMeshColliders}");
        sb.AppendLine($"Rigidbody: {rigidbodies:N0}（非Kinematic {rigidbodyNonKinematic:N0} / Continuous系 {rigidbodyContinuous:N0}）/ Joint: {joints:N0} / Cloth: {cloths:N0}");
        sb.AppendLine($"ParticleSystem: {particles:N0}（最大粒子数合計 {particleMaxTotal:N0} / Collision有効 {particleCollision:N0} / Noise {particleNoise:N0} / Trails {particleTrails:N0} / SubEmitters {particleSubEmitters:N0}）");
        sb.AppendLine($"AudioSource: {audioSources:N0}（2D {audio2d} / PlayOnAwake {audioPlayOnAwake} / Clip未設定PlayOnAwake {audioNoClipPlayOnAwake}）/ ユニーククリップ: {uniqueAudioClips.Count:N0} (推定 {audioBytes / (1024f * 1024f):F1} MB, 合計 {audioSeconds:F0} 秒)");
        sb.AppendLine($"Animator: {animators:N0}（AlwaysAnimate {animatorAlways} / Controller未設定 {animatorNoController}）/ Canvas: {canvases:N0}（WorldSpace {canvasWorld} / Overlay {canvasOverlay}） / 有効なCamera: {enabledCameras:N0} / Terrain: {terrains:N0}（木 {terrainTrees:N0} 本 / heightmap最大 {terrainHeightmapMax}）");
        sb.AppendLine($"UdonBehaviour: {udonCount:N0} / ミラー: {mirrors} / 動画プレイヤー: {videoPlayers}");
        sb.AppendLine($"Missing Script: {missingScripts:N0} / GraphicRaycaster: {graphicRaycasters:N0}");
        sb.AppendLine($"PostProcess Volume: {postProcessVolumes} / Pickup: {pickups} / Station: {stations} / LightProbeGroup: {lightProbeGroups} / Occlusion: {occlusionPortals}");
        sb.AppendLine();
        sb.AppendLine("[目安メモ] ※公式ランク基準ではなく、削る場所を探すための目安");
        if (trisVisibleEstimate > 1000000) sb.AppendLine("- 近距離ポリゴン数が100万超。Top一覧の上位から削減・LOD検討");
        if (drawCallEstimate > 500) sb.AppendLine("- ドローコール推定が多い。静的オブジェクトの統合・マテリアル共通化検討");
        if (uniqueMaterials.Count > 100) sb.AppendLine("- マテリアル数が多い。テクスチャアトラス化・共通化検討");
        if (transparentMaterials > 20) sb.AppendLine("- 透明マテリアルが多い。描画順とオーバードローに注意");
        if (shadowCasterTris > trisVisibleEstimate / 2 && shadowCasterTris > 100000) sb.AppendLine("- 影キャスターのポリゴンが多い。小物や遠景は影を切ると効く");
        if (realtimeLightsEnabled > 4) sb.AppendLine("- 有効なRealtimeライトが多い。Baked/Mixedへの移行検討");
        if (shadowLightsEnabled > 1) sb.AppendLine("- 有効な影ありライトが複数。影は原則1灯に絞ると軽い");
        if (realtimeProbes > 0) sb.AppendLine("- RealtimeなReflectionProbeあり。Baked化できないか確認");
        if (nonConvexMeshColliders > 20) sb.AppendLine("- 非ConvexなMeshColliderが多い。簡易形状への置換検討");
        if (mirrors > 0) sb.AppendLine("- ミラーあり。解像度と映すレイヤーの絞り込みを確認");
        if (udonCount > 100) sb.AppendLine("- UdonBehaviourが多い。Update系の頻度・統合を確認");
        if (missingScripts > 0) sb.AppendLine("- Missing Scriptがある。納品物にスクリプトが欠けていないか確認");
        if (particleCollision > 0) sb.AppendLine("- Particle Collision有効なParticleSystemがある。衝突対象レイヤーと粒子数を確認");
        if (particleNoise > 0) sb.AppendLine("- Particle Noise有効なParticleSystemがある。粒子数が多いとCPU負荷が増える");
        if (directionalRealtimeEnabled > 1) sb.AppendLine("- 有効なRealtime Directionalライトが複数ある。太陽光は原則1灯に絞ると軽い");
        if (enabledCameras > 1) sb.AppendLine("- 有効なCameraが複数ある。RenderTexture用途でなければ描画が重なる");
        if (rigidbodyNonKinematic > 100) sb.AppendLine("- 非KinematicなRigidbodyが多い。物理演算の対象を絞れないか確認");
        if (trisVisibleEstimate > 250000 || drawCallEstimate > 150)
            sb.AppendLine("- Quest/Android対応を考える場合、この規模は削減が前提になる目安");
        if (textureBytes > 512L * 1024 * 1024) sb.AppendLine("- テクスチャ推定メモリが512MB超。解像度と圧縮形式を確認");

        if (_prevVisibleTris >= 0)
        {
            sb.AppendLine();
            sb.AppendLine("[前回スキャンとの差分]");
            sb.AppendLine($"近距離ポリゴン: {_prevVisibleTris:N0} → {trisVisibleEstimate:N0} ({trisVisibleEstimate - _prevVisibleTris:+#,##0;-#,##0;0})");
            sb.AppendLine($"ドローコール推定: {_prevDrawCalls:N0} → {drawCallEstimate:N0} ({drawCallEstimate - _prevDrawCalls:+#,##0;-#,##0;0})");
        }
        _prevVisibleTris = trisVisibleEstimate;
        _prevDrawCalls = drawCallEstimate;
        EditorPrefs.SetString("VRCWorldLoadChecker.PrevTris", trisVisibleEstimate.ToString());
        EditorPrefs.SetString("VRCWorldLoadChecker.PrevDrawCalls", drawCallEstimate.ToString());

        _report = sb.ToString();
        Repaint();
    }

    // 公式ランクの再現ではなく、削る優先度を掴むための粗い目安
    private static string EstimateGrade(long tris, long drawCalls, long textureBytes,
        int realtimeLights, int shadowLights)
    {
        int score = 0;
        if (tris > 2000000) score += 3; else if (tris > 1000000) score += 2; else if (tris > 500000) score += 1;
        if (drawCalls > 1000) score += 3; else if (drawCalls > 500) score += 2; else if (drawCalls > 250) score += 1;
        long texMb = textureBytes / (1024 * 1024);
        if (texMb > 1024) score += 3; else if (texMb > 512) score += 2; else if (texMb > 256) score += 1;
        if (realtimeLights > 8) score += 2; else if (realtimeLights > 4) score += 1;
        if (shadowLights > 2) score += 2; else if (shadowLights > 1) score += 1;
        if (score >= 9) return "E（かなり重い。Top一覧から大きく削る段階）";
        if (score >= 6) return "D（重い）";
        if (score >= 4) return "C（やや重い）";
        if (score >= 2) return "B（標準的）";
        return "A（軽い）";
    }

    private static void AccumulateRenderer(
        Renderer renderer,
        Mesh mesh,
        bool active,
        HashSet<Mesh> uniqueMeshes,
        HashSet<Material> uniqueMaterials,
        HashSet<Shader> uniqueShaders,
        HashSet<Texture> uniqueTextures,
        Dictionary<Material, int> materialSlots,
        List<RendererStat> rendererStats,
        Dictionary<Mesh, (long tris, long verts)> meshCache,
        List<(string label, UnityEngine.Object target)> issues,
        List<(Renderer renderer, int slots)> drawCallEntries,
        ref int shadowCasters,
        ref int batchingStaticRenderers,
        ref long transparentSlots,
        ref int disabledRenderers)
    {
        Material[] materials = renderer.sharedMaterials;
        if (active && !renderer.enabled) disabledRenderers++;
        if (active && renderer.enabled)
        {
            if (renderer.shadowCastingMode != ShadowCastingMode.ShadowsOnly)
            {
                drawCallEntries.Add((renderer, materials.Length));
            }
            if (renderer.shadowCastingMode != ShadowCastingMode.Off) shadowCasters++;
            if ((GameObjectUtility.GetStaticEditorFlags(renderer.gameObject) & StaticEditorFlags.BatchingStatic) != 0)
            {
                batchingStaticRenderers++;
            }
        }

        foreach (Material mat in materials)
        {
            if (mat == null) continue;
            if (active && renderer.enabled && mat.renderQueue >= 3000) transparentSlots++;
            materialSlots.TryGetValue(mat, out int slots);
            materialSlots[mat] = slots + 1;

            if (uniqueMaterials.Add(mat))
            {
                if (mat.shader != null) uniqueShaders.Add(mat.shader);
                foreach (string prop in mat.GetTexturePropertyNames())
                {
                    Texture tex = mat.GetTexture(prop);
                    if (tex != null) uniqueTextures.Add(tex);
                }
            }
        }

        if (active && renderer.enabled && materials.Length > 4 && issues.Count < 200)
        {
            issues.Add(($"マテリアルスロット {materials.Length} 個: {renderer.name}", renderer.gameObject));
        }

        if (mesh == null) return;
        uniqueMeshes.Add(mesh);

        if (!meshCache.TryGetValue(mesh, out var cached))
        {
            long tris = 0;
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                if (mesh.GetTopology(i) == MeshTopology.Triangles)
                {
                    tris += mesh.GetIndexCount(i) / 3;
                }
            }
            cached = (tris, mesh.vertexCount);
            meshCache[mesh] = cached;
            if (tris > EditorPrefs.GetInt(MeshTrisThresholdKey, 50000) && issues.Count < 200)
            {
                issues.Add(($"単体 {tris:N0} tris のメッシュ: {mesh.name}", mesh));
            }
        }

        rendererStats.Add(new RendererStat
        {
            Renderer = renderer,
            Tris = cached.tris,
            Verts = cached.verts,
            Active = active,
            Enabled = renderer.enabled,
            ShadowsOnly = renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly,
            CastsShadow = renderer.shadowCastingMode != ShadowCastingMode.Off,
            Slots = materials.Length,
        });
    }

    // ---- 自動更新 ----
    // マニフェスト(JSON): {"version":"3.1.0","url":"https://.../VRCWorldLoadChecker.cs","sha256":"...","notes":"..."}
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
        var request = UnityWebRequest.Get(manifestUrl);
        request.timeout = 30;
        request.SendWebRequest().completed += _ =>
        {
            if (request.result != UnityWebRequest.Result.Success)
            {
                string error = request.error;
                request.Dispose();
                if (!silent && _updateRetryCount < 1)
                {
                    _updateRetryCount++;
                    _updateInProgress = false;
                    _updateStatus = "更新確認に失敗したため再試行します…";
                    Repaint();
                    CheckForUpdate(silent: false);
                    return;
                }
                _updateRetryCount = 0;
                _updateInProgress = false;
                if (!silent) _updateStatus = $"更新確認に失敗: {error}";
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
                _updateStatus = $"マニフェストの解析に失敗: {e.Message}";
                Repaint();
                return;
            }

            if (manifest == null || string.IsNullOrEmpty(manifest.version) || string.IsNullOrEmpty(manifest.url))
            {
                _updateStatus = "マニフェストの形式が不正です。";
                Repaint();
                return;
            }

            if (!Version.TryParse(manifest.version, out Version latest) ||
                !Version.TryParse(ToolVersion, out Version current))
            {
                _updateStatus = $"マニフェストのバージョン形式が不正です: {manifest.version}";
                Repaint();
                return;
            }
            if (latest <= current)
            {
                _updateStatus = $"最新版です (v{ToolVersion})。";
                Repaint();
                return;
            }

            bool autoApply = EditorPrefs.GetBool(AutoApplyKey, true);
            if (!autoApply &&
                !EditorUtility.DisplayDialog("更新があります",
                    $"v{ToolVersion} → v{manifest.version}\n{manifest.notes}\n\n適用しますか？",
                    "適用する", "あとで"))
            {
                _updateStatus = $"v{manifest.version} が利用可能です（未適用）。";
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
        _updateStatus = $"v{manifest.version} をダウンロード中…"
            + (string.IsNullOrEmpty(manifest.notes) ? "" : $"\n{manifest.notes}");
        Repaint();
        var request = UnityWebRequest.Get(manifest.url);
        request.timeout = 60;
        request.SendWebRequest().completed += _ =>
        {
            if (request.result != UnityWebRequest.Result.Success)
            {
                _updateStatus = $"ダウンロードに失敗: {request.error}";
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
            if (!text.Contains("class VRCWorldLoadChecker") ||
                !text.Contains($"ToolVersion = \"{manifest.version}\""))
            {
                _updateStatus = "ダウンロード内容が想定と違うため更新を中止しました。";
                Repaint();
                return;
            }

            {
                using (var sha = SHA256.Create())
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
                File.Copy(fullPath, fullPath + ".bak.txt", overwrite: true);
                File.WriteAllBytes(fullPath, bytes);
                _updateStatus = $"v{manifest.version} に更新しました。再コンパイル後に反映されます。";
                AssetDatabase.Refresh();
            }
            catch (Exception e)
            {
                _updateStatus = $"更新の適用に失敗: {e.Message}";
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
            File.Copy(backup, fullPath, overwrite: true);
            _updateStatus = "前バージョンに戻しました。再コンパイル後に反映されます。";
            AssetDatabase.Refresh();
        }
        catch (Exception e)
        {
            _updateStatus = $"ロールバックに失敗: {e.Message}";
        }
    }

    private void ExportReport()
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string path = EditorUtility.SaveFilePanel("レポートを保存", "",
            "world-load-report-" + stamp + ".txt", "txt");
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
        string path = EditorUtility.SaveFilePanel("Top一覧をCSV保存", "",
            "world-load-top-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv", "csv");
        if (string.IsNullOrEmpty(path)) return;

        var sb = new StringBuilder();
        sb.AppendLine("tris,verts,active,enabled,shadowsOnly,castsShadow,slots,rendererType,path");
        foreach (var entry in _topRenderers)
        {
            if (entry.Renderer == null) continue;
            string objPath = GetPath(entry.Renderer.transform).Replace("\"", "\"\"");
            sb.AppendLine($"{entry.Tris},{entry.Verts},{entry.Active},{entry.Enabled},{entry.ShadowsOnly},{entry.CastsShadow},{entry.Slots},{entry.Renderer.GetType().Name},\"{objPath}\"");
        }
        try
        {
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            _exportStatus = "Top一覧CSVを保存しました: " + path;
        }
        catch (Exception e)
        {
            _exportStatus = "CSV保存に失敗: " + e.Message;
        }
        Repaint();
    }

    private void ExportIssuesCsv()
    {
        string path = EditorUtility.SaveFilePanel("気になる点をCSV保存", "",
            "world-load-issues-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv", "csv");
        if (string.IsNullOrEmpty(path)) return;

        var sb = new StringBuilder();
        sb.AppendLine("no,label,targetName,targetType");
        int issueNo = 0;
        foreach (var (label, target) in _issues)
        {
            issueNo++;
            string targetName = target != null ? target.name.Replace("\"", "\"\"") : "";
            string targetType = target != null ? target.GetType().Name : "";
            sb.AppendLine(issueNo + ",\"" + label.Replace("\"", "\"\"") + "\",\"" +
                targetName + "\"," + targetType);
        }
        try
        {
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            _exportStatus = "気になる点CSVを保存しました: " + path;
        }
        catch (Exception e)
        {
            _exportStatus = "CSV保存に失敗: " + e.Message;
        }
        Repaint();
    }

    private static string GetPath(Transform t)
    {
        var parts = new List<string>();
        while (t != null)
        {
            parts.Add(t.name);
            t = t.parent;
        }
        parts.Reverse();
        return string.Join("/", parts);
    }
}
