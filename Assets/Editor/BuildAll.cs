using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

// Headless project setup + builds for the Unity district project.
// Entry: -executeMethod BuildAll.RunAll (setup + windows + android + linux-dev)
public static class BuildAll
{
    const string CarPath = "Assets/Models/m4.fbx";
    const string CharPath = "Assets/Models/m54.fbx";
    const string ScenePath = "Assets/Scenes/Main.unity";

    static readonly string[] VehicleIds = { "m4", "silvia", "wraith", "dawn", "moto_ev" };
    static string VehPath(string id) { return "Assets/Models/" + id + ".fbx"; }

    // Configure one FBX importer; loopPredicate (lowercase clip name -> bool)
    // marks which baked clips loop. Returns the imported clip list.
    static List<AnimationClip> ConfigureModel(string path, ModelImporterAnimationType animType,
        bool importAnim, bool readable, Func<string, bool> loopPredicate)
    {
        var imp = AssetImporter.GetAtPath(path) as ModelImporter;
        if (imp == null) { Debug.LogWarning("SETUP no importer for " + path); return new List<AnimationClip>(); }
        imp.animationType = animType;
        imp.importAnimation = importAnim;
        imp.isReadable = readable;
        if (importAnim && loopPredicate != null)
        {
            var cas = imp.clipAnimations;
            if (cas == null || cas.Length == 0) cas = imp.defaultClipAnimations;
            bool changed = false;
            foreach (var ca in cas)
            {
                if (loopPredicate(ca.name.ToLowerInvariant()))
                {
                    ca.loopTime = true;
                    changed = true;
                    Debug.Log("SETUP loop clip " + path + " :: " + ca.name);
                }
            }
            if (changed) imp.clipAnimations = cas;
        }
        imp.SaveAndReimport();
        var clips = new List<AnimationClip>();
        foreach (var obj in AssetDatabase.LoadAllAssetsAtPath(path))
        {
            var clip = obj as AnimationClip;
            if (clip != null && !clip.name.StartsWith("__preview__")) clips.Add(clip);
        }
        return clips;
    }

    static AnimatorController MakeSingleStateController(string ctrlPath, AnimationClip clip, string stateName)
    {
        Directory.CreateDirectory("Assets/Resources");
        if (File.Exists(ctrlPath)) AssetDatabase.DeleteAsset(ctrlPath);
        var ctrl = AnimatorController.CreateAnimatorControllerAtPath(ctrlPath);
        var root = ctrl.layers[0].stateMachine;
        var st = root.AddState(stateName);
        st.motion = clip;
        root.defaultState = st;
        return ctrl;
    }

    public static void Setup()
    {
        // --- M54: Generic + ALL clips loop (the FBX bakes loop=False; a 1.17 s
        // non-looping Walk plays once and freezes = "gliding" defect) ---
        ConfigureModel(CharPath, ModelImporterAnimationType.Generic, true, false, n => true);
        // --- Fleet FBXs ---
        ConfigureModel(VehPath("m4"), ModelImporterAnimationType.Generic, true, false, n => n.Contains("showcase"));
        ConfigureModel(VehPath("silvia"), ModelImporterAnimationType.Generic, true, false, n => n.Contains("showcase"));
        ConfigureModel(VehPath("wraith"), ModelImporterAnimationType.Generic, true, true, n => n.Contains("showcase"));
        ConfigureModel(VehPath("dawn"), ModelImporterAnimationType.Generic, true, true, n => n.Contains("showcase"));
        ConfigureModel(VehPath("moto_x5"), ModelImporterAnimationType.None, false, true, null); // X5 (vehicle id stays "moto_ev")
        // --- Dancers ---
        var leiaClips = ConfigureModel("Assets/Models/leia.fbx", ModelImporterAnimationType.Generic, true, false, n => n.Contains("dance"));
        var michClips = ConfigureModel("Assets/Models/michelle.fbx", ModelImporterAnimationType.Generic, true, false, n => n.Contains("dance") || n.Contains("samba"));

        // --- Animator controller from the M54 clips (states: Idle/Walk/Run/Dance) ---
        Directory.CreateDirectory("Assets/Resources");
        const string ctrlPath = "Assets/Resources/M54Controller.controller";
        var clips = new Dictionary<string, AnimationClip>();
        foreach (var obj in AssetDatabase.LoadAllAssetsAtPath(CharPath))
        {
            var clip = obj as AnimationClip;
            if (clip == null || clip.name.StartsWith("__preview__")) continue;
            string low = clip.name.ToLowerInvariant();
            if (low.Contains("idle")) clips["Idle"] = clip;
            else if (low.Contains("walk")) clips["Walk"] = clip;
            else if (low.Contains("run")) clips["Run"] = clip;
            else if (low.Contains("dance")) clips["Dance"] = clip;
            Debug.Log("SETUP clip found: " + clip.name);
        }
        if (File.Exists(ctrlPath)) AssetDatabase.DeleteAsset(ctrlPath);
        var ctrl = AnimatorController.CreateAnimatorControllerAtPath(ctrlPath);
        var root = ctrl.layers[0].stateMachine;
        AnimatorState idleState = null;
        foreach (var kv in clips)
        {
            var st = root.AddState(kv.Key);
            st.motion = kv.Value;
            if (kv.Key == "Idle") idleState = st;
        }
        if (idleState != null) root.defaultState = idleState;
        Debug.Log("SETUP controller states: " + string.Join(",", new List<string>(clips.Keys)));

        // --- Dancer controllers (single looping Dance state) ---
        AnimationClip leiaDance = null, michDance = null;
        foreach (var c in leiaClips) if (c.name.ToLowerInvariant().Contains("dance")) leiaDance = c;
        foreach (var c in michClips) { string l = c.name.ToLowerInvariant(); if (l.Contains("dance") || l.Contains("samba")) michDance = c; }
        if (leiaDance != null) { MakeSingleStateController("Assets/Resources/LeiaDance.controller", leiaDance, "Dance"); Debug.Log("SETUP LeiaDance <- " + leiaDance.name); }
        else Debug.LogWarning("SETUP leia dance clip NOT found");
        if (michDance != null) { MakeSingleStateController("Assets/Resources/MichelleDance.controller", michDance, "Dance"); Debug.Log("SETUP MichelleDance <- " + michDance.name); }
        else Debug.LogWarning("SETUP michelle dance clip NOT found");

        // --- Map-batch additions: extra dancers (longest clip = the dance),
        // posed statics (no animation), Apache (no animation) ---
        foreach (var dn in new[] { "adriana", "alina", "anna", "arianna", "beachbabe", "cc4girl" /* bunny deleted at user order 2026-11-26, never re-add */ })
        {
            var dc = ConfigureModel("Assets/Models/" + dn + ".fbx", ModelImporterAnimationType.Generic, true, false, n => true);
            AnimationClip best = null;
            foreach (var c in dc) if (best == null || c.length > best.length) best = c;
            string cap = char.ToUpperInvariant(dn[0]) + dn.Substring(1);
            if (best != null) { MakeSingleStateController("Assets/Resources/" + cap + "Dance.controller", best, "Dance"); Debug.Log("SETUP " + cap + "Dance <- " + best.name + " len=" + best.length.ToString("F1")); }
            else Debug.LogWarning("SETUP " + dn + " dance clip NOT found");
        }
        foreach (var sn in new[] { "bikinisit", "dresswoman", "elara", "kayla", "seated22", "seated30", "sexypose" })
            ConfigureModel("Assets/Models/" + sn + ".fbx", ModelImporterAnimationType.Generic, false, true, null);
        ConfigureModel("Assets/Models/apache.fbx", ModelImporterAnimationType.None, false, true, null);

        // --- Inspect-mode clip library: every "showcase" clip per vehicle ---
        var lib = ScriptableObject.CreateInstance<ClipLibrary>();
        foreach (var id in VehicleIds)
        {
            if (id == "moto_ev") continue;
            foreach (var obj in AssetDatabase.LoadAllAssetsAtPath(VehPath(id)))
            {
                var clip = obj as AnimationClip;
                if (clip == null || clip.name.StartsWith("__preview__")) continue;
                if (clip.name.ToLowerInvariant().Contains("showcase"))
                {
                    lib.entries.Add(new ClipLibrary.Entry { key = id, clipName = clip.name, clip = clip });
                    Debug.Log("SETUP showcase " + id + " :: " + clip.name + " len=" + clip.length.ToString("F1"));
                }
            }
        }
        const string libPath = "Assets/Resources/ClipLibrary.asset";
        if (File.Exists(libPath)) AssetDatabase.DeleteAsset(libPath);
        AssetDatabase.CreateAsset(lib, libPath);
        AssetDatabase.SaveAssets();
        Debug.Log("SETUP ClipLibrary entries=" + lib.entries.Count);

        // --- Keep runtime-found shaders in player builds (skybox + the
        // e-moto's vertex-colour zone shader, both found via Shader.Find) ---
        var graphics = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>("ProjectSettings/GraphicsSettings.asset");
        var so = new SerializedObject(graphics);
        var arr = so.FindProperty("m_AlwaysIncludedShaders");
        foreach (var shaderName in new[] { "Skybox/Procedural", "Skybox/Cubemap", "Skybox/Panoramic", "Custom/VertexColor", "Custom/VertexColorLit", "Custom/MapDetailLit", "Custom/SkidMark", "Unlit/Transparent", "Custom/NewCityGround", "Custom/NewCityDecal", "Custom/SkyPanoramic", "Custom/SZSurface", "Custom/SZFoliage", "Custom/LampUnlit", "Custom/ExhaustSmoke", "Custom/ExhaustFlame" })
        {
            var sh = Shader.Find(shaderName);
            bool present = false;
            for (int i = 0; i < arr.arraySize; i++)
                if (arr.GetArrayElementAtIndex(i).objectReferenceValue == sh) present = true;
            if (!present && sh != null)
            {
                arr.InsertArrayElementAtIndex(arr.arraySize);
                arr.GetArrayElementAtIndex(arr.arraySize - 1).objectReferenceValue = sh;
                so.ApplyModifiedProperties();
            }
        }

        // --- Map collision FBXs must be CPU-readable: MeshCollider cooking
        // in the player fails on non-accessible meshes (dfs2 shipped with
        // Read/Write off -> its colliders silently never existed in builds,
        // while the editor always has access and masked it). ---
        foreach (var mid in new[] { "burnin", "sunshine", "central", "dfs2" })
        {
            string p = "Assets/Resources/Maps/" + mid + "_collision.fbx";
            var imp = AssetImporter.GetAtPath(p) as ModelImporter;
            if (imp != null && !imp.isReadable)
            {
                imp.isReadable = true;
                imp.SaveAndReimport();
                Debug.Log("SETUP collision readable: " + p);
            }
        }

        // --- Scene with bootstrap ---
        Directory.CreateDirectory("Assets/Scenes");
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var boot = new GameObject("Bootstrap");
        var main = boot.AddComponent<GameMain>();
        main.carPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(CarPath);
        main.charPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(CharPath);
        main.silviaPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(VehPath("silvia"));
        main.wraithPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(VehPath("wraith"));
        main.dawnPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(VehPath("dawn"));
        main.motoPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(VehPath("moto_x5")); // X5, not the moto_ev placeholder
        main.leiaPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Models/leia.fbx");
        main.michellePrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Models/michelle.fbx");
        var extraDancers = new List<GameObject>();
        foreach (var dn in new[] { "adriana", "alina", "anna", "arianna", "beachbabe", "cc4girl" /* bunny deleted at user order 2026-11-26, never re-add */ })
        {
            var pf = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Models/" + dn + ".fbx");
            if (pf != null) extraDancers.Add(pf); else Debug.LogWarning("SETUP missing dancer prefab " + dn);
        }
        main.extraDancerPrefabs = extraDancers.ToArray();
        var statics = new List<GameObject>();
        foreach (var sn in new[] { "bikinisit", "dresswoman", "elara", "kayla", "seated22", "seated30", "sexypose" })
        {
            var pf = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Models/" + sn + ".fbx");
            if (pf != null) statics.Add(pf); else Debug.LogWarning("SETUP missing static prefab " + sn);
        }
        main.staticPrefabs = statics.ToArray();
        main.heliPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Models/apache.fbx");
        EditorSceneManager.SaveScene(scene, ScenePath);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };

        // --- Player settings: FORCE LANDSCAPE (user defect #2: build was portrait) ---
        PlayerSettings.productName = "MotoDistrictUnity";
        PlayerSettings.companyName = "Rabbit";
        PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Android, "com.rabbit.motonative.phase1.unity");
        PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel24;
        PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
        PlayerSettings.defaultInterfaceOrientation = UIOrientation.LandscapeLeft;
        PlayerSettings.allowedAutorotateToLandscapeLeft = true;
        PlayerSettings.allowedAutorotateToLandscapeRight = true;
        PlayerSettings.allowedAutorotateToPortrait = false;
        PlayerSettings.allowedAutorotateToPortraitUpsideDown = false;
        Debug.Log("SETUP done");
    }

    // SkySetup finds Skybox/Cubemap + Skybox/Panoramic via Shader.Find at
    // runtime; without AlwaysIncluded they are stripped from the player
    // and the sky silently falls back to procedural. Setup() maintains
    // the list, but BuildLinuxDev/BuildAndroid/BuildWindows do not run
    // Setup, so re-ensure (and persist) it on every build.
    public static void EnsureAlwaysIncludedShaders()
    {
        var graphics = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>("ProjectSettings/GraphicsSettings.asset");
        if (graphics == null) { Debug.LogWarning("BUILD AlwaysIncluded: GraphicsSettings not found"); return; }
        var so = new SerializedObject(graphics);
        var arr = so.FindProperty("m_AlwaysIncludedShaders");
        bool changed = false;
        foreach (var shaderName in new[] { "Skybox/Procedural", "Skybox/Cubemap", "Skybox/Panoramic", "Custom/VertexColor", "Custom/VertexColorLit", "Custom/MapDetailLit", "Custom/SkidMark", "Unlit/Transparent", "Custom/NewCityGround", "Custom/NewCityDecal", "Custom/SkyPanoramic", "Custom/SZSurface", "Custom/SZFoliage", "Custom/LampUnlit", "Custom/ExhaustSmoke", "Custom/ExhaustFlame" })
        {
            var sh = Shader.Find(shaderName);
            if (sh == null) { Debug.LogWarning("BUILD AlwaysIncluded: shader not found " + shaderName); continue; }
            bool present = false;
            for (int i = 0; i < arr.arraySize; i++)
                if (arr.GetArrayElementAtIndex(i).objectReferenceValue == sh) present = true;
            if (!present)
            {
                arr.InsertArrayElementAtIndex(arr.arraySize);
                arr.GetArrayElementAtIndex(arr.arraySize - 1).objectReferenceValue = sh;
                changed = true;
                Debug.Log("BUILD AlwaysIncluded added " + shaderName);
            }
        }
        if (changed) { so.ApplyModifiedProperties(); AssetDatabase.SaveAssets(); }
        Debug.Log("BUILD AlwaysIncluded count=" + arr.arraySize);
    }

    // Blocky car shadows on phones: Built-in RP's Graphics tier settings
    // default to cascadedShadowMaps=OFF for Android/iOS, which compiles
    // UNITY_NO_SCREENSPACE_SHADOWS into the player. Every cascade count /
    // soft-shadow request from the graphics menu is then ignored and the
    // whole shadow distance lands in one map. Turn cascades on for every
    // mobile tier before each build (persisted to ProjectSettings).
    // Reflection keeps this compiling on 2022.3 and 6000.x alike.
    public static void EnsureMobileCascadedShadows()
    {
        try
        {
            var egs = Type.GetType("UnityEditor.Rendering.EditorGraphicsSettings, UnityEditor");
            var tsType = Type.GetType("UnityEditor.Rendering.TierSettings, UnityEditor");
            if (egs == null || tsType == null) { Debug.LogWarning("BUILD CSM: tier API not found"); return; }
            var get = egs.GetMethod("GetTierSettings", new[] { typeof(BuildTargetGroup), typeof(UnityEngine.Rendering.GraphicsTier) });
            var set = egs.GetMethod("SetTierSettings", new[] { typeof(BuildTargetGroup), typeof(UnityEngine.Rendering.GraphicsTier), tsType });
            var fld = tsType.GetField("cascadedShadowMaps");
            var prop = fld == null ? tsType.GetProperty("cascadedShadowMaps") : null;
            if (get == null || set == null || (fld == null && prop == null)) { Debug.LogWarning("BUILD CSM: tier members not found"); return; }
            foreach (var grp in new[] { BuildTargetGroup.Android, BuildTargetGroup.iOS })
                foreach (var tier in new[] { UnityEngine.Rendering.GraphicsTier.Tier1, UnityEngine.Rendering.GraphicsTier.Tier2, UnityEngine.Rendering.GraphicsTier.Tier3 })
                {
                    object ts = get.Invoke(null, new object[] { grp, tier });
                    bool was = fld != null ? (bool)fld.GetValue(ts) : (bool)prop.GetValue(ts);
                    if (!was)
                    {
                        if (fld != null) fld.SetValue(ts, true); else prop.SetValue(ts, true);   // ts is boxed: the set lands in the box
                        set.Invoke(null, new object[] { grp, tier, ts });
                    }
                    Debug.Log($"BUILD CSM {grp} {tier} cascadedShadowMaps {was} -> true");
                }
            AssetDatabase.SaveAssets();
        }
        catch (Exception e) { Debug.LogWarning("BUILD CSM failed: " + e.Message); }
    }

    static void BuildOne(string outPath, BuildTarget target, BuildOptions opts, string label)
    {
        EnsureAlwaysIncludedShaders();
        EnsureMobileCascadedShadows();
        var rep = BuildPipeline.BuildPlayer(new[] { ScenePath }, outPath, target, opts);
        var s = rep.summary;
        Debug.Log($"BUILD_RESULT {label} result={s.result} size={s.totalSize} time_s={s.totalTime.TotalSeconds:F1} errors={s.totalErrors} out={outPath}");
        if (s.result != BuildResult.Succeeded) throw new Exception("build failed: " + label);
    }

    public static void BuildWindows()
    {
        BuildOne("build/windows/moto_district.exe", BuildTarget.StandaloneWindows64, BuildOptions.None, "windows");
    }

    public static void BuildAndroid()
    {
        BuildOne("build/android/moto_district.apk", BuildTarget.Android, BuildOptions.None, "android");
    }

    public static void BuildLinuxDev()
    {
        BuildOne("build/linux/moto_district.x86_64", BuildTarget.StandaloneLinux64, BuildOptions.Development, "linux_dev");
    }

    public static void RunAll()
    {
        try
        {
            Setup();
            BuildWindows();
            BuildAndroid();
            BuildLinuxDev();
            Debug.Log("BUILD_ALL_OK");
            EditorApplication.Exit(0);
        }
        catch (Exception e)
        {
            Debug.LogError("BUILD_ALL_FAILED " + e);
            EditorApplication.Exit(1);
        }
    }
}
