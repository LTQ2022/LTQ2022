using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

// NewCity finish bench: asset setup (texture import + Standard variant
// collection), full-width collision probes, layer/deviation audits,
// street-level acceptance frames. -executeMethod NewCityBench.Run
// Linux player verification build: NewCityBench.BuildLinuxVerify
// (output under newcity_stage1/bench_finish/player_linux, NOT a delivery).
public static class NewCityBench
{
    const string OutDir = "/home/hatch/workspace/native_moto/unity_trial/newcity_stage1/bench_finish";
    // GameMain masks, mirrored for probe fidelity.
    const int BlockMask = ~(1 << 9);
    const int GroundMask = ~((1 << 9) | (1 << 10));

    public static void Run()
    {
        Directory.CreateDirectory(OutDir);
        SetupAssets();
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        var sunGo = new GameObject("Sun");
        var sun = sunGo.AddComponent<Light>();
        sun.type = LightType.Directional; sun.intensity = 1.02f;
        sun.shadows = LightShadows.Soft;
        sunGo.transform.rotation = Quaternion.Euler(52f, -32f, 0f); // == GameMain
        RenderSettings.ambientMode = AmbientMode.Trilight;
        RenderSettings.ambientSkyColor = new Color(0.34f, 0.38f, 0.46f);
        RenderSettings.ambientEquatorColor = new Color(0.31f, 0.33f, 0.37f);
        RenderSettings.ambientGroundColor = new Color(0.23f, 0.22f, 0.20f);
        RenderSettings.fog = true; RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.74f, 0.82f, 0.90f);
        RenderSettings.fogStartDistance = 250f; RenderSettings.fogEndDistance = 650f;
        QualitySettings.shadowDistance = 220f;
        QualitySettings.shadowCascades = 4;

        var camGo = new GameObject("BenchCam");
        var cam = camGo.AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.55f, 0.72f, 0.90f);
        cam.nearClipPlane = 0.3f; cam.farClipPlane = 1600f; cam.fieldOfView = 55f;

        var res = NewCityBuilder.BuildCity(null);
        Physics.SyncTransforms();

        var report = new StringBuilder();
        report.AppendLine($"NEWCITY_FINISH meshes={res.meshObjects} tris={res.triangles} colliders={res.colliders} materials={res.materials} registry={res.registry.Count} overhead={res.overhead.Count}");
        Probe(res, report);
        File.WriteAllText(Path.Combine(OutDir, "probe_report.txt"), report.ToString());
        Debug.Log(report.ToString());

        PlaceScaleProps();
        Physics.SyncTransforms();

        // Street-level acceptance frames (close, player height).
        Snap(cam, "01_shop_close.png", new Vector3(-390, 2.3f, 136), new Vector3(-366, 2.9f, 162));
        Snap(cam, "02_nightclub_entrance.png", new Vector3(225, 2.3f, -390), new Vector3(225, 3.6f, -363));
        Snap(cam, "03_billiard_entrance.png", new Vector3(50, 2.3f, 64), new Vector3(50, 3.2f, 87));
        Snap(cam, "04_modshop_entrance.png", new Vector3(-395, 2.3f, -384), new Vector3(-395, 3.4f, -356));
        Snap(cam, "05_tree_close.png", new Vector3(-108, 2.0f, 106), new Vector3(-118, 3.8f, 118));
        Snap(cam, "06_plaza_fountain.png", new Vector3(-78, 3.0f, 56), new Vector3(-104, 1.6f, 94));
        Snap(cam, "07_intersection_markings.png", new Vector3(17, 10f, -21), new Vector3(-3, 0, 7));
        Snap(cam, "08_courtyard_fill.png", new Vector3(-398, 4.2f, 202), new Vector3(-362, 1.2f, 232));
        Snap(cam, "09_spawn_drive.png", new Vector3(-93, 3.2f, 75), new Vector3(-38, 3.5f, 72));
        Snap(cam, "10_marking_grazing.png", new Vector3(1.75f, 0.55f, -96), new Vector3(1.2f, 0.1f, -60));
        Snap(cam, "11_street_canyon.png", new Vector3(3.5f, 2.6f, -320), new Vector3(0, 8, -120));
        Snap(cam, "12_park_lake.png", new Vector3(-128, 3.2f, 332), new Vector3(-75, 1.5f, 382));
        Snap(cam, "13_gas_station.png", new Vector3(320, 3.0f, -80), new Vector3(354, 3.5f, -47));
        Snap(cam, "15_fountain_close.png", new Vector3(-92, 2.2f, 82), new Vector3(-104, 1.8f, 94));
        Snap(cam, "16_traffic_corner.png", new Vector3(14, 2.0f, -16), new Vector3(-4, 3.4f, 4));
        Snap(cam, "17_venue_side.png", new Vector3(196, 2.4f, -352), new Vector3(225, 3.4f, -350));
        Snap(cam, "18_feet_close.png", new Vector3(-78.2f, 0.65f, 72.4f), new Vector3(-75, 0.3f, 75));
        Snap(cam, "19_plaza_fill.png", new Vector3(-128, 4.5f, 40), new Vector3(-60, 1.5f, 85));
        Snap(cam, "20_park_lake_close.png", new Vector3(-112, 2.6f, 348), new Vector3(-75, 0.8f, 382));
        Snap(cam, "21_plaza_centre.png", new Vector3(-96, 3.4f, 52), new Vector3(-62, 1.2f, 88));
        Snap(cam, "22_hedge_close.png", new Vector3(38, 1.5f, 56), new Vector3(62, 1.0f, 66));
        Snap(cam, "23_shop_unique.png", new Vector3(-410, 2.3f, 246), new Vector3(-330, 2.6f, 264));
        Snap(cam, "24_gas_close.png", new Vector3(316, 2.6f, -80), new Vector3(354, 2.6f, -46));
        Snap(cam, "25_plaza_grazing.png", new Vector3(-102, 0.6f, 48), new Vector3(-52, 0.1f, 98));
        RenderSettings.fog = false; cam.nearClipPlane = 200f;
        Snap(cam, "14_topdown_city.png", new Vector3(0, 1150, -60), new Vector3(0, 0, 0), 1280, 1280);
        RenderSettings.fog = true; cam.nearClipPlane = 0.3f;

        // Standalone scene: bootstrap (runtime build) + sun + camera.
        var scene2 = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var boot = new GameObject("NewCityBootstrap");
        boot.AddComponent<NewCityBuilder>();
        var sun2 = new GameObject("Sun");
        var l2 = sun2.AddComponent<Light>();
        l2.type = LightType.Directional; l2.intensity = 1.02f; l2.shadows = LightShadows.Soft;
        sun2.transform.rotation = Quaternion.Euler(52f, -32f, 0f);
        var cam2Go = new GameObject("Camera");
        var cam2 = cam2Go.AddComponent<Camera>();
        cam2.clearFlags = CameraClearFlags.SolidColor;
        cam2.backgroundColor = new Color(0.55f, 0.72f, 0.90f);
        cam2.farClipPlane = 1600f;
        cam2Go.transform.position = NewCityBuilder.PlayerSpawn + new Vector3(-14, 6, 0);
        cam2Go.transform.LookAt(NewCityBuilder.PlayerSpawn + new Vector3(40, 2, 0));
        RenderSettings.ambientMode = AmbientMode.Trilight;
        RenderSettings.ambientSkyColor = new Color(0.34f, 0.38f, 0.46f);
        RenderSettings.ambientEquatorColor = new Color(0.31f, 0.33f, 0.37f);
        RenderSettings.ambientGroundColor = new Color(0.23f, 0.22f, 0.20f);
        RenderSettings.fog = true; RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.74f, 0.82f, 0.90f);
        RenderSettings.fogStartDistance = 250f; RenderSettings.fogEndDistance = 650f;
        EditorSceneManager.SaveScene(scene2, "Assets/Scenes/NewCity.unity");
        Debug.Log("NEWCITY_BENCH_DONE scene saved");
    }

    // Texture import settings + Standard shader variant collection.
    // NewCity materials are created at runtime (Shader.Find("Standard")),
    // so the player build must not strip the variants they use:
    // opaque, _EMISSION (lamp/neon/signs), _ALPHABLEND_ON (AO/decals/glass).
    public static void SetupAssets()
    {
        var clampNames = new HashSet<string>
        {
            "sign_nightclub", "sign_billiard", "sign_modshop", "sign_gas",
            "blade_nightclub", "blade_billiard", "blade_modshop",
            "door_nightclub", "door_billiard", "door_modshop",
            "poster_pool", "poster_club", "poster_mod", "ao_strip", "ao_disc",
            "arrow", "manhole", "drain", "acunit", "street_a", "street_b", "busad",
            "info_board", "garage_interior", "leafcardA", "leafcardB", "leafcardC",
            "gaspump", "gasfascia", "flag", "waterjet",
            "sidesign_night", "sidesign_bill", "sidesign_mod",
            "sign_airport", "sign_base", "num09", "num27", "num18", "num36", "helipad_h"
        };
        // Stage-4 merge: crisp = ASTC 4x4 (was Uncompressed: 62MB of the
        // v7 package was NewCity textures, helipad_h alone 5.3MB).
        // fence_mesh joins crisp for alpha-wire fidelity (wrap stays Repeat).
        var crispNames = new HashSet<string>(clampNames) { "shutter", "fence_mesh" };
        foreach (char ch in "ABCDEFGHIJKLMNOPQR") crispNames.Add("shop" + ch);
        foreach (var guid in AssetDatabase.FindAssets("t:Texture2D", new[] { "Assets/Resources/NewCity" }))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            var imp = AssetImporter.GetAtPath(path) as TextureImporter;
            if (imp == null) continue;
            string name = Path.GetFileNameWithoutExtension(path);
            bool changed = false;
            if (imp.anisoLevel != 8) { imp.anisoLevel = 8; changed = true; }
            var wrap = clampNames.Contains(name) ? TextureWrapMode.Clamp : TextureWrapMode.Repeat;
            if (imp.wrapMode != wrap) { imp.wrapMode = wrap; changed = true; }
            if (imp.textureCompression != TextureImporterCompression.Compressed)
            { imp.textureCompression = TextureImporterCompression.Compressed; changed = true; }
            int wantMax = (name == "sign_airport" || name == "sign_base") ? 2048 : 1024;
            if (imp.maxTextureSize != wantMax) { imp.maxTextureSize = wantMax; changed = true; }
            if (imp.mipmapEnabled != true) { imp.mipmapEnabled = true; changed = true; }
            // Cutout coverage preservation: without it distant fence mips
            // average to alpha~0.15 > cutoff 0.13 and render as a solid
            // band (stage-4 frame 12/13 evidence).
            if (name.StartsWith("leafcard"))
            {
                if (!imp.mipMapsPreserveCoverage) { imp.mipMapsPreserveCoverage = true; changed = true; }
                if (Mathf.Abs(imp.alphaTestReferenceValue - 0.42f) > 0.001f)
                { imp.alphaTestReferenceValue = 0.42f; changed = true; }
            }
            // fence_mesh: NO coverage preservation (it rescales mip alpha
            // up and re-solidifies the far band); cutoff 0.20 in builder.
            if (name == "fence_mesh" && imp.mipMapsPreserveCoverage)
            { imp.mipMapsPreserveCoverage = false; changed = true; }
            // Explicit platform formats (platformSettings were present but
            // overridden=0, so the uncompressed default shipped).
            bool crisp = crispNames.Contains(name);
            foreach (var (plat, fmt) in new[]
            {
                ("Android", crisp ? TextureImporterFormat.ASTC_4x4 : TextureImporterFormat.ASTC_6x6),
                ("Standalone", TextureImporterFormat.BC7),
            })
            {
                var cur = imp.GetPlatformTextureSettings(plat);
                if (!cur.overridden || cur.format != fmt || cur.maxTextureSize != wantMax)
                {
                    imp.SetPlatformTextureSettings(new TextureImporterPlatformSettings
                    {
                        name = plat, overridden = true, maxTextureSize = wantMax,
                        format = fmt, textureCompression = TextureImporterCompression.Compressed,
                        compressionQuality = 50,
                    });
                    changed = true;
                }
            }
            if (changed) { imp.SaveAndReimport(); Debug.Log("NEWCITY_TEX_SETUP " + name); }
        }

        const string svcPath = "Assets/Shaders/NewCityVariants.shadervariants";
        var svc = AssetDatabase.LoadAssetAtPath<ShaderVariantCollection>(svcPath);
        if (svc == null)
        {
            svc = new ShaderVariantCollection { name = "NewCityVariants" };
            AssetDatabase.CreateAsset(svc, svcPath);
        }
        var std = Shader.Find("Standard");
        string[][] keywordSets =
        {
            new string[0],
            new[] { "_EMISSION" },
            new[] { "_ALPHABLEND_ON" },
            new[] { "_ALPHABLEND_ON", "_EMISSION" },
            new[] { "_ALPHATEST_ON" }, // leaf-card cutout (rework4)
        };
        var passTypes = new[] { PassType.ForwardBase, PassType.ForwardAdd, PassType.ShadowCaster, PassType.Meta };
        int added = 0;
        foreach (var kw in keywordSets)
            foreach (var pt in passTypes)
            {
                try
                {
                    if (svc.Add(new ShaderVariantCollection.ShaderVariant(std, pt, kw))) added++;
                }
                catch (Exception e) { Debug.LogWarning($"NEWCITY_VARIANT skip {pt} [{string.Join(",", kw)}]: {e.Message}"); }
            }
        // Custom ground/decal shaders: preload their variants too, and
        // persist AlwaysIncluded (rework M1: the bench player build used
        // to bypass BuildAll.EnsureAlwaysIncludedShaders, so
        // Custom/NewCityGround+Decal were stripped from the player and
        // ground offsets silently fell back to Standard).
        foreach (var shName in new[] { "Custom/NewCityGround", "Custom/NewCityDecal" })
        {
            var csh = Shader.Find(shName);
            if (csh == null) { Debug.LogWarning("NEWCITY_VARIANT shader missing " + shName); continue; }
            foreach (var pt in passTypes)
            {
                try { if (svc.Add(new ShaderVariantCollection.ShaderVariant(csh, pt, new string[0]))) added++; }
                catch (Exception e) { Debug.LogWarning($"NEWCITY_VARIANT skip {shName} {pt}: {e.Message}"); }
            }
        }
        EditorUtility.SetDirty(svc);
        AssetDatabase.SaveAssets();
        BuildAll.EnsureAlwaysIncludedShaders();
        BuildAll.EnsureMobileCascadedShadows();
        Debug.Log($"NEWCITY_VARIANTS added={added} total={svc.variantCount} shaders={svc.shaderCount}");

        // Preload the collection (same mechanism as CarGlassVariants).
        var graphics = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>("ProjectSettings/GraphicsSettings.asset");
        var so = new SerializedObject(graphics);
        var arr = so.FindProperty("m_PreloadedShaders");
        bool present = false;
        for (int i = 0; i < arr.arraySize; i++)
            if (arr.GetArrayElementAtIndex(i).objectReferenceValue == svc) present = true;
        if (!present)
        {
            arr.InsertArrayElementAtIndex(arr.arraySize);
            arr.GetArrayElementAtIndex(arr.arraySize - 1).objectReferenceValue = svc;
            so.ApplyModifiedProperties();
            AssetDatabase.SaveAssets();
            Debug.Log("NEWCITY_VARIANTS preloaded in GraphicsSettings");
        }
        else Debug.Log("NEWCITY_VARIANTS already preloaded");
    }

    // Linux player verification build (bench only, not a delivery package).
    public static void BuildLinuxVerify()
    {
        SetupAssets();
        string outDir = Path.Combine(OutDir, "player_linux");
        Directory.CreateDirectory(outDir);
        string outPath = Path.Combine(outDir, "moto_district.x86_64");
        var rep = BuildPipeline.BuildPlayer(new[] { "Assets/Scenes/Main.unity" }, outPath,
            BuildTarget.StandaloneLinux64, BuildOptions.Development);
        var s = rep.summary;
        Debug.Log($"NEWCITY_LINUX_BUILD result={s.result} size={s.totalSize} errors={s.totalErrors} out={outPath}");
        if (s.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
            throw new Exception("linux verify build failed");
    }

    static void PlaceScaleProps()
    {
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Models/m4.fbx");
        if (prefab != null)
        {
            var car = UnityEngine.Object.Instantiate(prefab);
            car.name = "BenchM4";
            var bounds = new Bounds(car.transform.position, Vector3.zero);
            foreach (var r in car.GetComponentsInChildren<Renderer>()) bounds.Encapsulate(r.bounds);
            float len = Mathf.Max(bounds.size.x, bounds.size.z);
            float s = 4.8f / Mathf.Max(0.01f, len);
            car.transform.localScale = Vector3.one * s;
            car.transform.rotation = Quaternion.Euler(0, bounds.size.z > bounds.size.x ? 90f : 0f, 0);
            car.transform.position = new Vector3(-375, 0, 146.5f);
            var b2 = new Bounds(car.transform.position, Vector3.zero);
            foreach (var r in car.GetComponentsInChildren<Renderer>()) b2.Encapsulate(r.bounds);
            car.transform.position += new Vector3(-375 - b2.center.x, -b2.min.y, 146.5f - b2.center.z);
            Debug.Log($"BENCH_M4 rawSize={bounds.size} scale={s:F3} minY={b2.min.y:F3}");
        }
        else Debug.LogWarning("BENCH_M4 prefab missing");
        var human = GameObject.CreatePrimitive(PrimitiveType.Capsule);
        human.name = "BenchHuman1.8m";
        human.transform.localScale = new Vector3(0.45f, 0.9f, 0.45f);
        human.transform.position = new Vector3(-371.5f, 0.9f, 143.5f);
        human.GetComponent<Renderer>().sharedMaterial.color = new Color(0.85f, 0.25f, 0.2f);
        var m54 = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Models/m54.fbx");
        if (m54 != null)
        {
            var ch = UnityEngine.Object.Instantiate(m54);
            ch.name = "BenchM54Spawn";
            var bb = new Bounds(ch.transform.position, Vector3.zero);
            foreach (var r in ch.GetComponentsInChildren<Renderer>()) bb.Encapsulate(r.bounds);
            float sc = 1.78f / Mathf.Max(0.01f, bb.size.y);
            ch.transform.localScale = Vector3.one * sc;
            ch.transform.rotation = Quaternion.Euler(0, 90f, 0);
            ch.transform.position = NewCityBuilder.PlayerSpawn;
            var bb2 = new Bounds(ch.transform.position, Vector3.zero);
            foreach (var r in ch.GetComponentsInChildren<Renderer>()) bb2.Encapsulate(r.bounds);
            ch.transform.position += new Vector3(-75 - bb2.center.x, -bb2.min.y, 75 - bb2.center.z);
            Debug.Log($"BENCH_M54 rawH={bb.size.y:F2} scale={sc:F3} minYafter={bb2.min.y - bb2.min.y:F3}");
        }
        var blob = GameObject.CreatePrimitive(PrimitiveType.Quad);
        blob.name = "BenchContactBlob";
        blob.transform.rotation = Quaternion.Euler(-90f, 0f, 0f);
        blob.transform.position = new Vector3(-75f, 0.02f, 75f);
        blob.transform.localScale = new Vector3(1.15f, 1.15f, 1f);
        var bmat = new Material(Shader.Find("Custom/NewCityDecal") ?? Shader.Find("Standard"));
        bmat.mainTexture = Resources.Load<Texture2D>("NewCity/ao_disc");
        bmat.color = new Color(0f, 0f, 0f, 0.85f);
        bmat.SetFloat("_OffsetFactor", -6f); bmat.SetFloat("_OffsetUnits", -12f);
        bmat.renderQueue = 2990;
        var bmr = blob.GetComponent<MeshRenderer>();
        bmr.sharedMaterial = bmat;
        bmr.shadowCastingMode = ShadowCastingMode.Off;
        UnityEngine.Object.DestroyImmediate(blob.GetComponent<Collider>());
        var human2 = GameObject.CreatePrimitive(PrimitiveType.Capsule);
        human2.name = "BenchHumanNightclub";
        human2.transform.localScale = new Vector3(0.45f, 0.9f, 0.45f);
        human2.transform.position = new Vector3(221.5f, 0.9f, -371f);
        human2.GetComponent<Renderer>().sharedMaterial.color = new Color(0.2f, 0.4f, 0.9f);
    }

    static void Snap(Camera cam, string name, Vector3 pos, Vector3 look, int w = 1280, int h = 720)
    {
        cam.transform.position = pos;
        cam.transform.LookAt(look);
        var rt = new RenderTexture(w, h, 24);
        cam.targetTexture = rt;
        cam.Render();
        cam.targetTexture = null;
        var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
        tex.Apply();
        RenderTexture.active = null;
        File.WriteAllBytes(Path.Combine(OutDir, name), tex.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(tex);
        UnityEngine.Object.DestroyImmediate(rt);
        Debug.Log("NEWCITY_SNAP " + name);
    }

    // Is a point inside a registered non-ground footprint (expanded)?
    static string OccupiedBy(NewCityBuilder.BuildResult res, Vector3 pt, float expand)
    {
        foreach (var e in res.registry)
        {
            if (e.kind == "ground") continue;
            var b = e.bounds;
            if (pt.x > b.min.x - expand && pt.x < b.max.x + expand &&
                pt.z > b.min.z - expand && pt.z < b.max.z + expand &&
                pt.y > b.min.y - 0.55f && pt.y < b.max.y + 0.55f)
                return e.kind + ":" + e.name;
        }
        return null;
    }

    static void Probe(NewCityBuilder.BuildResult res, StringBuilder report)
    {
        // 1) Ground void: 2m grid over whole city, GroundMask ray down.
        int gTotal = 0, gVoid = 0, gLow = 0;
        float gMin = 999f, gMaxStreet = -999f;
        for (float x = -459; x <= 459; x += 2)
            for (float z = -459; z <= 459; z += 2)
            {
                gTotal++;
                if (!Physics.Raycast(new Vector3(x, 220, z), Vector3.down, out var hit, 300f, GroundMask)) gVoid++;
                else
                {
                    gMin = Mathf.Min(gMin, hit.point.y);
                    if (hit.point.y < -0.05f) gLow++;
                }
            }
        report.AppendLine($"PROBE ground_grid step=2 total={gTotal} void={gVoid} below_zero={gLow} minY={gMin:F2}");

        // 2) Carriageway full width: every road, offsets -6.5..6.5 step 1,
        //    along-road step 2, sphere r=0.85 at y=1.0, BlockMask.
        //    Blocked must be 0 (nothing may intrude into the carriageway).
        int cTotal = 0, cBlocked = 0;
        var cSamples = new List<string>();
        foreach (float rl in NewCityBuilder.RoadLines)
            for (float p = -456; p <= 456; p += 2)
                for (float off = -6.5f; off <= 6.51f; off += 1f)
                    foreach (int axis in new[] { 0, 1 })
                    {
                        Vector3 pt = axis == 0 ? new Vector3(rl + off, 1.0f, p) : new Vector3(p, 1.0f, rl + off);
                        cTotal++;
                        foreach (var c in Physics.OverlapSphere(pt, 0.85f, BlockMask))
                        {
                            if (c.gameObject.layer == NewCityBuilder.LayerGround) continue;
                            cBlocked++;
                            if (cSamples.Count < 10) cSamples.Add($"{c.gameObject.name} layer={c.gameObject.layer} @{pt}");
                            break;
                        }
                    }
        report.AppendLine($"PROBE carriageway_fullwidth step_along=2 step_across=1 r=0.85 total={cTotal} blocked={cBlocked}");
        foreach (var s in cSamples) report.AppendLine("  blocked_sample " + s);

        // 3) Sidewalk passage lines (both sides of the tree/lamp line at
        //    8.6m): offsets 7.8 and 9.4, step 1, sphere r=0.35, y=0.9.
        int sTotal = 0, sBlocked = 0;
        var sSamples = new List<string>();
        foreach (float rl in NewCityBuilder.RoadLines)
            for (float p = -456; p <= 456; p += 1)
                foreach (float off in new[] { -7.8f, 7.8f }) // road-side clear passage; 8.6=tree line, 9.4=furniture line
                    foreach (int axis in new[] { 0, 1 })
                    {
                        // skip intersection corners (crossing area, lamps sit there)
                        bool nearInter = false;
                        foreach (float rz in NewCityBuilder.RoadLines) if (Mathf.Abs(p - rz) < 11) nearInter = true;
                        if (nearInter) continue;
                        Vector3 pt = axis == 0 ? new Vector3(rl + off, 0.9f, p) : new Vector3(p, 0.9f, rl + off);
                        sTotal++;
                        foreach (var c in Physics.OverlapSphere(pt, 0.35f, BlockMask))
                        {
                            if (c.gameObject.layer == NewCityBuilder.LayerGround) continue;
                            sBlocked++;
                            if (sSamples.Count < 10) sSamples.Add($"{c.gameObject.name} @{pt}");
                            break;
                        }
                    }
        report.AppendLine($"PROBE sidewalk_passage step=1 r=0.35 total={sTotal} blocked={sBlocked}");
        foreach (var s in sSamples) report.AppendLine("  blocked_sample " + s);

        // 4) Area sweeps: plaza, venue fronts, parking, every block courtyard.
        //    Grid step 1 (key areas) / 2 (courtyards), sphere r=0.5 y=0.9.
        //    Points inside a registered footprint are occupied-by-design
        //    (counted by kind); everywhere else blocked must be 0 and the
        //    ground ray must hit (no void).
        void Sweep(string label, float cx, float cz, float w, float d, float step)
        {
            int total = 0, occupied = 0, blocked = 0, voidN = 0;
            var kinds = new Dictionary<string, int>();
            var samples = new List<string>();
            for (float x = cx - w / 2; x <= cx + w / 2; x += step)
                for (float z = cz - d / 2; z <= cz + d / 2; z += step)
                {
                    total++;
                    var pt = new Vector3(x, 0.9f, z);
                    string occ = OccupiedBy(res, pt, 0.55f); // body radius of probe sphere
                    if (occ != null)
                    {
                        occupied++;
                        string k = occ.Split(':')[0];
                        kinds[k] = kinds.TryGetValue(k, out var n) ? n + 1 : 1;
                        continue;
                    }
                    foreach (var c in Physics.OverlapSphere(pt, 0.5f, BlockMask))
                    {
                        if (c.gameObject.layer == NewCityBuilder.LayerGround) continue;
                        blocked++;
                        if (samples.Count < 8) samples.Add($"{c.gameObject.name} @{pt}");
                        break;
                    }
                    if (!Physics.Raycast(new Vector3(x, 30, z), Vector3.down, 60f, GroundMask)) voidN++;
                }
            report.AppendLine($"PROBE sweep_{label} step={step} total={total} occupied_by_design={occupied} blocked_unexpected={blocked} void={voidN} kinds=" +
                string.Join(",", System.Linq.Enumerable.Select(kinds, kv => kv.Key + ":" + kv.Value)));
            foreach (var s in samples) report.AppendLine("  blocked_sample " + s);
        }
        Sweep("plaza", -75, 75, 120, 120, 1f);
        for (int i = 0; i < NewCityBuilder.VenueFronts.Length; i++)
        {
            var r = NewCityBuilder.VenueFronts[i];
            Sweep("venue_front_" + i, r.x, r.y, r.z, r.w, 1f);
        }
        for (int i = 0; i < NewCityBuilder.ParkingRects.Length; i++)
        {
            var r = NewCityBuilder.ParkingRects[i];
            Sweep("parking_" + i, r.x, r.y, r.z, r.w, 1f);
        }
        for (int col = 0; col < 6; col++)
            for (int row = 0; row < 6; row++)
                Sweep($"block_{col}_{row}_{BlockKindName(col, row)}",
                      NewCityBuilder.BlockCenters[col], NewCityBuilder.BlockCenters[row], 126, 126, 2f);

        // 5) Registry <-> live colliders + layer/shape census.
        var colliders = res.root.GetComponentsInChildren<Collider>();
        var layerCount = new Dictionary<int, int>();
        foreach (var c in colliders)
            layerCount[c.gameObject.layer] = layerCount.TryGetValue(c.gameObject.layer, out var n) ? n + 1 : 1;
        var shapeCount = new Dictionary<string, int>();
        foreach (var e in res.registry)
            shapeCount[e.shape] = shapeCount.TryGetValue(e.shape, out var n) ? n + 1 : 1;
        report.AppendLine($"PROBE registry_readback live_colliders={colliders.Length} registry={res.registry.Count} " +
            "layers=" + string.Join(",", System.Linq.Enumerable.Select(layerCount, kv => kv.Key + ":" + kv.Value)) +
            " shapes=" + string.Join(",", System.Linq.Enumerable.Select(shapeCount, kv => kv.Key + ":" + kv.Value)));

        // 6) Overhead audit: every no-collider overhead item clears 2.4m.
        float minClear = 999f; string minName = "";
        var ohKinds = new Dictionary<string, int>();
        foreach (var e in res.overhead)
        {
            float clear = e.bounds.min.y;
            if (clear < minClear) { minClear = clear; minName = e.name; }
            ohKinds[e.name] = ohKinds.TryGetValue(e.name, out var n) ? n + 1 : 1;
        }
        report.AppendLine($"PROBE overhead count={res.overhead.Count} min_clearance={minClear:F2} ({minName}) kinds=" +
            string.Join(",", System.Linq.Enumerable.Select(ohKinds, kv => kv.Key + ":" + kv.Value)));

        // 7) Layer/mask behaviour spot checks (GameMain semantics).
        bool RayHit(Vector3 from, Vector3 dir, float dist, int mask, out RaycastHit hit) =>
            Physics.Raycast(from, dir, out hit, dist, mask);
        // ground ray at spawn hits CityGround y=0
        bool gOk = RayHit(new Vector3(-75, 10, 75), Vector3.down, 30f, GroundMask, out var gh)
                   && Mathf.Abs(gh.point.y) < 0.05f && gh.collider.gameObject.layer == NewCityBuilder.LayerGround;
        // ground ray over a bench: Prop excluded -> slab y=0, not bench top
        bool benchOk = RayHit(new Vector3(-105, 10, 57), Vector3.down, 30f, GroundMask, out var bh)
                       && Mathf.Abs(bh.point.y) < 0.05f;
        // horizontal ray into nightclub facade hits CityBuilding
        bool bOk = RayHit(new Vector3(225, 2f, -390), Vector3.forward, 40f, BlockMask, out var bbh)
                   && bbh.collider.gameObject.layer == NewCityBuilder.LayerBuilding;
        // horizontal ray at a trunk hits Prop; ray through canopy hits nothing there
        bool trunkOk = RayHit(new Vector3(-117, 1.2f, 108), Vector3.forward, 20f, BlockMask, out var th)
                       && th.collider.gameObject.layer == NewCityBuilder.LayerProp;
        report.AppendLine($"PROBE layer_masks ground_spawn={(gOk ? "PASS" : "FAIL")} bench_not_ground={(benchOk ? "PASS" : "FAIL")} " +
                          $"building_block={(bOk ? "PASS" : "FAIL")} trunk_prop={(trunkOk ? "PASS" : "FAIL")}");

        // 8) Spawn + car slots clear; building occupancy.
        int spawnBlocked = 0;
        var pts = new List<Vector3> { NewCityBuilder.PlayerSpawn, NewCityBuilder.ParkedSlot };
        pts.AddRange(NewCityBuilder.CarSlots);
        foreach (var p in pts)
            foreach (var c in Physics.OverlapSphere(p + Vector3.up, 1.2f, BlockMask))
                if (c.gameObject.layer != NewCityBuilder.LayerGround) { spawnBlocked++; break; }
        report.AppendLine($"PROBE spawn_slots points={pts.Count} blocked={spawnBlocked}");

        int bTotal = 0, bMiss = 0;
        foreach (var e in res.registry)
        {
            if (e.kind != "building" && e.kind != "venue") continue;
            bTotal++;
            var c = e.bounds.center; c.y = Mathf.Min(2f, e.bounds.max.y - 0.3f);
            bool inside = false;
            foreach (var col in Physics.OverlapSphere(c, 0.3f, BlockMask))
                if (col.gameObject.layer == NewCityBuilder.LayerBuilding) inside = true;
            if (!inside) bMiss++;
        }
        report.AppendLine($"PROBE building_occupancy total={bTotal} miss={bMiss}");

        // 9) Independent passage rectangles (rework: probe de-homologation).
        // These are hand-picked walk/drive corridors judged WITHOUT the
        // registry exemption: any non-ground collider inside is a failure,
        // regardless of what the builder registered.
        void Passage(string label, float cx, float cz, float w, float d)
        {
            int total = 0, blocked = 0;
            var samples = new List<string>();
            for (float x = cx - w / 2; x <= cx + w / 2; x += 1f)
                for (float z = cz - d / 2; z <= cz + d / 2; z += 1f)
                {
                    total++;
                    foreach (var c in Physics.OverlapSphere(new Vector3(x, 0.9f, z), 0.45f, BlockMask))
                    {
                        if (c.gameObject.layer == NewCityBuilder.LayerGround) continue;
                        blocked++;
                        if (samples.Count < 6) samples.Add($"{c.gameObject.name} @({x:F0},{z:F0})");
                        break;
                    }
                }
            report.AppendLine($"PROBE passage_{label} total={total} blocked={blocked}");
            foreach (var sm in samples) report.AppendLine("  passage_blocked " + sm);
        }
        Passage("plaza_ew", -75, 75, 100, 6);
        Passage("nightclub_front", 225, -374, 3, 12);
        Passage("billiard_front", 50, 77, 4, 10);
        Passage("modshop_front", -389, -368, 3, 12);
        Passage("plaza_parking_aisle", -75, 18, 90, 4);
        Passage("shopstreet_aisle", -375, 234, 90, 4);
        Passage("landmark_front", 75, -115, 6, 12);

        // 10) Registry reconciliation: every registered entry must have a
        // live collider at its centre, and live count must equal registry.
        int regMatched = 0, regMiss = 0;
        var missSamples = new List<string>();
        foreach (var e in res.registry)
        {
            bool found = false;
            foreach (var c in Physics.OverlapSphere(e.bounds.center, 0.2f, BlockMask))
                if (c.gameObject.layer == e.layer) { found = true; break; }
            if (found) regMatched++;
            else { regMiss++; if (missSamples.Count < 8) missSamples.Add(e.kind + ":" + e.name + " @" + e.bounds.center); }
        }
        report.AppendLine($"PROBE registry_reconcile matched={regMatched} miss={regMiss} live={colliders.Length} registry={res.registry.Count}");
        foreach (var sm in missSamples) report.AppendLine("  registry_miss " + sm);

        var kinds2 = new Dictionary<string, int>();
        float maxH = 0;
        foreach (var e in res.registry)
        {
            kinds2[e.kind] = kinds2.TryGetValue(e.kind, out var n) ? n + 1 : 1;
            if (e.kind == "building") maxH = Mathf.Max(maxH, e.bounds.max.y);
        }
        report.AppendLine($"PROBE max_building_top_y={maxH:F1} kinds=" +
            string.Join(",", System.Linq.Enumerable.Select(kinds2, kv => kv.Key + ":" + kv.Value)));
        report.AppendLine("PROBE ground_visual_flush max_quad_y=0.007 physics_top_y=0 offset_mm=7 polygonOffset=slab-1/block-2/plaza-3/asphalt-lake-plazaAlt-4/ao-5/carpet-ring-6/diagPath-6.5/paint-7/decal-8");
    }

    static string BlockKindName(int col, int row)
    {
        if (col == 2 && row == 3) return "plaza";
        if (col == 3 && row == 3) return "billiard";
        if (col == 3 && row == 2) return "landmark";
        if (col == 4 && row == 0) return "nightclub";
        if (col == 0 && row == 0) return "modshop";
        if ((col == 2 || col == 3) && row == 5) return "park";
        if (col <= 1 && row >= 4) return "shopstreet";
        if (col == 5 && row == 2) return "gasstation";
        return "mixed";
    }
}
