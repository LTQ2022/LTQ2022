using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

// Stage-4 merge bench: texture import audit/apply, full probes,
// acceptance frames, renderer/material/shadow counts, render timing.
// -executeMethod NewCityStage4Bench.Run
// -executeMethod NewCityStage4Bench.ApplyTextures (texture rules only)
public static class NewCityStage4Bench
{
    const string OutDir = "/home/hatch/workspace/native_moto/unity_trial/newcity_stage4/bench_fix";
    const int BlockMask = ~(1 << 9);
    const int GroundMask = ~((1 << 9) | (1 << 10));

    // ---------------- texture rules ----------------
    // Audit finding (v7): platformSettings existed but overridden=0 on
    // 457/473 textures, so the Default platform shipped: NewCity crisp
    // signs Uncompressed (62MB uncompressed in package), everything else
    // max1024 automatic. Rules below set explicit Android ASTC +
    // Standalone BC7 overrides. Sign/military-plate readability: crisp
    // text textures get ASTC 4x4 at full source resolution (NewCity via
    // NewCityBench.SetupAssets, burnin signs atlas stays ASTC 5x5 4096).
    public static void ApplyTextures()
    {
        NewCityBench.SetupAssets(); // NewCity + SVC + AlwaysIncluded
        int changed = 0, total = 0;
        var log = new StringBuilder();
        foreach (var guid in AssetDatabase.FindAssets("t:Texture2D", new[] { "Assets/Resources" }))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (path.Contains("/NewCity/") || path.Contains("/TexApache/")) continue;
            var imp = AssetImporter.GetAtPath(path) as TextureImporter;
            if (imp == null) continue;
            total++;
            string name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            TextureImporterFormat fmt; int maxSize;
            Classify(path, name, out fmt, out maxSize);
            bool ch = false;
            if (imp.textureCompression != TextureImporterCompression.Compressed)
            { imp.textureCompression = TextureImporterCompression.Compressed; ch = true; }
            if (imp.maxTextureSize != maxSize) { imp.maxTextureSize = maxSize; ch = true; }
            if (!imp.mipmapEnabled) { imp.mipmapEnabled = true; ch = true; }
            foreach (var (plat, f) in new[] { ("Android", fmt), ("Standalone", TextureImporterFormat.BC7) })
            {
                var cur = imp.GetPlatformTextureSettings(plat);
                if (!cur.overridden || cur.format != f || cur.maxTextureSize != maxSize)
                {
                    imp.SetPlatformTextureSettings(new TextureImporterPlatformSettings
                    {
                        name = plat, overridden = true, maxTextureSize = maxSize,
                        format = f, textureCompression = TextureImporterCompression.Compressed,
                        compressionQuality = 50,
                    });
                    ch = true;
                }
            }
            if (ch) { imp.SaveAndReimport(); changed++; log.AppendLine($"TEX {path} -> {fmt} max{maxSize}"); }
        }
        Directory.CreateDirectory(OutDir);
        File.WriteAllText(Path.Combine(OutDir, "texture_apply.txt"),
            $"textures={total} changed={changed}\n" + log);
        Debug.Log($"STAGE4_TEX total={total} changed={changed}");
    }

    static void Classify(string path, string name, out TextureImporterFormat fmt, out int maxSize)
    {
        fmt = TextureImporterFormat.ASTC_6x6; maxSize = 1024;
        bool nonColor = name.Contains("metallicroughness") || name.Contains("_orm")
                     || name.Contains("roughness") || name.Contains("clearcoat");
        bool normal = name.Contains("normal") || name.Contains("nrm");
        bool hairAlpha = name.Contains("transparency") && name.Contains("basecolor");
        if (path.Contains("/MapTex/"))
        {
            // Old-map atlases: signs/buildings keep 4096 ASTC 5x5 (plate
            // readability), street/misc 4096 ASTC 6x6, rest smaller.
            if (name.Contains("signs_atlas") || name.Contains("buildings"))
            { fmt = TextureImporterFormat.ASTC_5x5; maxSize = 4096; }
            else if (name.Contains("street") || name.Contains("misc"))
            { fmt = TextureImporterFormat.ASTC_6x6; maxSize = 4096; }
            else if (name.Contains("transparent")) { fmt = TextureImporterFormat.ASTC_6x6; maxSize = 2048; }
            else { fmt = TextureImporterFormat.ASTC_6x6; maxSize = 512; }
            return;
        }
        if (path.Contains("/Sky/")) { fmt = TextureImporterFormat.ASTC_6x6; maxSize = 2048; return; }
        // Stage-4 fix P2: fighter/tank hero vehicles keep 2048
        // (skin_color/body_color source 2048, skin_normal 4096->2048;
        // ORM stays ASTC 8x8 but also at 2048 max).
        if (path.Contains("/tex_fighter/") || path.Contains("/tex_tank/"))
        {
            maxSize = 2048;
            fmt = nonColor ? TextureImporterFormat.ASTC_8x8 : TextureImporterFormat.ASTC_6x6;
            return;
        }
        bool staticFigure = path.Contains("/TexElara/") || path.Contains("/TexKayla/")
            || path.Contains("/TexBikinisit/") || path.Contains("/TexDresswoman/")
            || path.Contains("/TexSeated") || path.Contains("/TexSexypose/");
        if (staticFigure)
        {
            // Slimming principle: static figures, exterior at distance.
            maxSize = 512;
            fmt = (nonColor || normal) ? TextureImporterFormat.ASTC_8x8
                : hairAlpha ? TextureImporterFormat.ASTC_4x4 : TextureImporterFormat.ASTC_6x6;
            return;
        }
        if (nonColor) { fmt = TextureImporterFormat.ASTC_8x8; maxSize = 512; return; }
        if (normal) { fmt = TextureImporterFormat.ASTC_6x6; maxSize = 1024; return; }
        if (hairAlpha) { fmt = TextureImporterFormat.ASTC_4x4; maxSize = 1024; return; }
        // Tiny body parts: 1024 -> 512 (teeth/tongue/eyes/nails/lashes).
        if (name.Contains("teeth") || name.Contains("tongue") || name.Contains("eye")
            || name.Contains("cornea") || name.Contains("nails") || name.Contains("lash")
            || name.Contains("tearline"))
        { fmt = TextureImporterFormat.ASTC_6x6; maxSize = 512; return; }
        fmt = TextureImporterFormat.ASTC_6x6; maxSize = 1024;
    }

    // ---------------- bench ----------------
    public static void Run()
    {
        Directory.CreateDirectory(OutDir);
        ApplyTextures();
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var sunGo = new GameObject("Sun");
        var sun = sunGo.AddComponent<Light>();
        sun.type = LightType.Directional; sun.intensity = 1.02f;
        sun.shadows = LightShadows.Soft;
        sunGo.transform.rotation = Quaternion.Euler(52f, -32f, 0f);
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
        cam.nearClipPlane = 0.3f; cam.farClipPlane = 2600f; cam.fieldOfView = 55f;

        var res = NewCityBuilder.BuildCity(null);
        var club = NewCityStage3Venues.BuildClubInterior(null);
        var pool = NewCityStage3Venues.BuildPoolInterior(null);
        club.SetActive(true); pool.SetActive(true);
        Physics.SyncTransforms();
        var report = new StringBuilder();
        int fail = 0;
        void Check(string name, bool ok, string info)
        {
            if (!ok) fail++;
            report.AppendLine($"CHECK {name} {(ok ? "PASS" : "FAIL")} {info}");
        }
        report.AppendLine($"STAGE4 meshes={res.meshObjects} tris={res.triangles} colliders={res.colliders} materials={res.materials} registry={res.registry.Count} overhead={res.overhead.Count} clubCols={NewCityStage3Venues.ClubColliderCount} poolCols={NewCityStage3Venues.PoolColliderCount}");

        // Renderer / material / shadow census (draw-call proxy).
        void Census(string label, GameObject root)
        {
            var rends = root.GetComponentsInChildren<Renderer>(true);
            var mats = new HashSet<Material>(); var meshes = new HashSet<Mesh>();
            long tris = 0; int casters = 0, pointLights = 0, enabled = 0;
            foreach (var r in rends)
            {
                if (r.enabled) enabled++;
                foreach (var m in r.sharedMaterials) if (m != null) mats.Add(m);
                var mf = r.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null)
                { meshes.Add(mf.sharedMesh); tris += mf.sharedMesh.triangles.Length / 3; }
                if (r.shadowCastingMode != ShadowCastingMode.Off) casters++;
            }
            foreach (var li in root.GetComponentsInChildren<Light>(true))
                if (li.type == LightType.Point) pointLights++;
            report.AppendLine($"CENSUS {label} renderers={rends.Length} enabledRenderers={enabled} materials={mats.Count} meshes={meshes.Count} tris={tris} shadowCasters={casters} pointLights={pointLights}");
        }
        Census("city", res.root); Census("club", club); Census("pool", pool);

        // Ground void scan (stage-2 grid, whole map).
        int voidCount = 0, groundPts = 0; string voidFirst = "";
        for (float x = -455; x <= 1985; x += 5f)
            for (float z = -705; z <= 865; z += 5f)
            {
                if (z < -700f) continue;
                if (x < 450f && z > 490f) continue;
                groundPts++;
                if (!Physics.Raycast(new Vector3(x, 60f, z), Vector3.down, out var hit, 70f, GroundMask)
                    || hit.point.y < -0.5f)
                { voidCount++; if (voidFirst == "") voidFirst = $"({x:F0},{z:F0})"; }
            }
        Check("ground_void", voidCount == 0, $"pts={groundPts} void={voidCount} first={voidFirst}");

        void Corridor(string name, Vector3 a, Vector3 b, float step = 4f, float r = 0.9f, float y = 1.2f)
        {
            int blocked = 0, pts = 0, lowHits = 0; string first = "";
            var lowNames = new HashSet<string>();
            float len = Vector3.Distance(a, b);
            for (float d = 0; d <= len; d += step)
            {
                var p = Vector3.Lerp(a, b, len < 0.01f ? 0 : d / len); p.y = y;
                pts++;
                bool hit = false;
                foreach (var col in Physics.OverlapSphere(p, r, BlockMask))
                {
                    // low colliders (kerbs/steps/paint envelopes) are
                    // counted, not blocking (stage-4 fix P2 stats)
                    if (col.bounds.max.y <= 0.4f)
                    { lowHits++; lowNames.Add(col.gameObject.name); continue; }
                    if (!hit)
                    {
                        blocked++; hit = true;
                        if (first == "") first = $"{col.gameObject.name} at ({p.x:F0},{p.z:F0}) top={col.bounds.max.y:F1}";
                    }
                }
            }
            Check("corridor_" + name, blocked == 0,
                $"pts={pts} blocked={blocked} lowHits={lowHits} lowKinds={lowNames.Count} {first}");
        }
        // Wide-road corridors also probed at +-1.5m lateral offset
        // (lane-change / off-centre driving clearance).
        void Corridor3(string name, Vector3 a, Vector3 b, float step = 4f)
        {
            var dir = (b - a); dir.y = 0f; dir.Normalize();
            var perp = new Vector3(-dir.z, 0f, dir.x) * 1.5f;
            Corridor(name, a, b, step);
            Corridor(name + "_offL", a + perp, b + perp, step);
            Corridor(name + "_offR", a - perp, b - perp, step);
        }
        Corridor3("ring_road", new Vector3(580, 0, -610), new Vector3(580, 0, 850));
        Corridor3("avenue_base_west", new Vector3(460, 0, 300), new Vector3(760, 0, 300));
        Corridor3("avenue_airport", new Vector3(460, 0, -150), new Vector3(940, 0, -150));
        Corridor3("coastal_road", new Vector3(-450, 0, -650), new Vector3(1900, 0, -650));
        Corridor3("airport_runway", new Vector3(760, 0, -500), new Vector3(1720, 0, -500));
        Corridor3("east_runway", new Vector3(1900, 0, -590), new Vector3(1900, 0, 790));
        Corridor3("fighter_taxi", new Vector3(1520, 0, 660), new Vector3(1900, 0, 660));
        Corridor3("airliner_taxi", new Vector3(1200, 0, -300), new Vector3(1900, 0, -300));
        Corridor3("base_south_gate", new Vector3(1100, 0, -60), new Vector3(1100, 0, 160));
        Corridor3("south_patrol_ew", new Vector3(600, 0, -30), new Vector3(1680, 0, -30));
        Corridor("plaza_ew", new Vector3(-125, 0, 75), new Vector3(-25, 0, 75), 2f, 0.45f, 0.9f);
        Corridor("club_door", new Vector3(225, 0, -374), new Vector3(225, 0, -346), 0.5f, 0.35f, 1.0f);
        Corridor("pool_door", new Vector3(50, 0, 76), new Vector3(50, 0, 92.8f), 0.5f, 0.35f, 1.0f);
        Corridor("pool_aisle_south", new Vector3(38, 0, 92.5f), new Vector3(62, 0, 92.5f), 1f, 0.35f, 1.0f);
        // start north of SW sofa (stage-3 probe endpoint sat in the sofa)
        Corridor("club_bar_aisle", new Vector3(212, 0, -358), new Vector3(212, 0, -340), 1f, 0.35f, 1.0f);
        // stage-4 fix P2: venue/forecourt corridors
        Corridor3("modshop_forecourt", new Vector3(-410, 0, -373), new Vector3(-386, 0, -373), 2f);
        Corridor3("gas_forecourt_lane", new Vector3(330, 0, -38), new Vector3(374, 0, -38), 2f);
        Corridor3("club_parking", new Vector3(210, 0, -383), new Vector3(238, 0, -383), 2f);
        Corridor3("pool_parking", new Vector3(34, 0, 73), new Vector3(64, 0, 73), 2f);
        Corridor3("city_main_street_ns", new Vector3(0, 0, -300), new Vector3(0, 0, 300), 4f);
        Corridor3("city_main_street_ew", new Vector3(-300, 0, 0), new Vector3(300, 0, 0), 4f);

        void Gate(string name, Vector3 a, Vector3 b)
        {
            int blocked = 0, pts = 0;
            float len = Vector3.Distance(a, b);
            for (float d = 0; d <= len; d += 2f)
            {
                var p = Vector3.Lerp(a, b, d / len); p.y = 1.2f; pts++;
                foreach (var col in Physics.OverlapSphere(p, 0.6f, BlockMask))
                    if (col.bounds.max.y > 0.4f) { blocked++; break; }
            }
            Check("gate_" + name, blocked == 0, $"pts={pts} blocked={blocked}");
        }
        Gate("base_east_70m", new Vector3(1780, 0, 626), new Vector3(1780, 0, 694));
        Gate("airport_east_70m", new Vector3(1780, 0, -334), new Vector3(1780, 0, -266));
        Gate("base_west", new Vector3(700, 0, 294), new Vector3(700, 0, 306));
        Gate("base_south", new Vector3(1094, 0, 20), new Vector3(1106, 0, 20));

        // Overhead clearance.
        float minClear = 999f; string minName = ""; int ohLow = 0;
        foreach (var e in res.overhead)
        {
            if (e.bounds.min.y < minClear) { minClear = e.bounds.min.y; minName = e.name; }
            if (e.bounds.min.y < 2.4f) ohLow++;
        }
        Check("overhead_clearance", ohLow == 0, $"count={res.overhead.Count} min={minClear:F2} ({minName}) below2.4={ohLow}");

        // Registry vs live colliders.
        var liveCols = res.root.GetComponentsInChildren<Collider>(true);
        Check("registry_live", liveCols.Length == res.registry.Count,
            $"live={liveCols.Length} registry={res.registry.Count}");

        // Stage-4 fix P2: per-entry registry bounds reconciliation --
        // every registry entry must match a distinct live collider
        // (name, centre, AABB size, layer).
        {
            var byName = new Dictionary<string, List<Collider>>();
            foreach (var c in liveCols)
            {
                string n = c.gameObject.name.StartsWith("col_")
                    ? c.gameObject.name.Substring(4) : c.gameObject.name;
                if (!byName.TryGetValue(n, out var l)) byName[n] = l = new List<Collider>();
                l.Add(c);
            }
            int matched = 0, mismatched = 0; string firstBad = "";
            foreach (var e in res.registry)
            {
                bool ok = false;
                if (byName.TryGetValue(e.name, out var cand))
                    for (int i = 0; i < cand.Count; i++)
                    {
                        var c = cand[i];
                        if (c.gameObject.layer != e.layer) continue;
                        if (Vector3.Distance(c.bounds.center, e.bounds.center) > 0.6f) continue;
                        var ds = c.bounds.size - e.bounds.size;
                        if (Mathf.Abs(ds.x) > 0.65f || Mathf.Abs(ds.y) > 0.65f || Mathf.Abs(ds.z) > 0.65f) continue;
                        cand.RemoveAt(i); ok = true; break;
                    }
                if (ok) matched++;
                else { mismatched++; if (firstBad == "") firstBad = $"{e.name} c={e.bounds.center} s={e.bounds.size} layer={e.layer}"; }
            }
            int leftover = 0; foreach (var l in byName.Values) leftover += l.Count;
            Check("registry_bounds_each", mismatched == 0 && leftover == 0,
                $"matched={matched}/{res.registry.Count} mismatched={mismatched} leftoverLive={leftover} firstBad={firstBad}");
        }
        // Venue collider live reconciliation (counted at build vs live).
        {
            int clubLive = club.GetComponentsInChildren<Collider>(true).Length;
            int poolLive = pool.GetComponentsInChildren<Collider>(true).Length;
            Check("venue_colliders_live",
                clubLive == NewCityStage3Venues.ClubColliderCount
                && poolLive == NewCityStage3Venues.PoolColliderCount,
                $"club live={clubLive} counted={NewCityStage3Venues.ClubColliderCount} pool live={poolLive} counted={NewCityStage3Venues.PoolColliderCount}");
        }

        // Dancer spots clear.
        int spotBlocked = 0;
        foreach (var s in NewCityStage3Venues.DancerSpots)
        {
            var p = s.pos + Vector3.up * 1.0f;
            foreach (var col in Physics.OverlapSphere(p, 0.32f, BlockMask))
            {
                if (col.bounds.max.y <= s.pos.y + 0.4f) continue;
                spotBlocked++;
                report.AppendLine($"DANCER_SPOT blocked at ({s.pos.x:F1},{s.pos.z:F1}) by {col.gameObject.name}");
                break;
            }
        }
        Check("dancer_spots", spotBlocked == 0, $"blocked={spotBlocked}/{NewCityStage3Venues.DancerSpots.Length}");

        // Entrance steps: pedestrian (CharacterController stepOffset
        // 0.35 > 0.16 riser) crosses; car low band ray hits the riser
        // (Prop layer, mount probe only passes Street).
        void Steps(string label, float cx, float doorZ)
        {
            bool carHit = Physics.Raycast(new Vector3(cx, 0.10f, doorZ - 4f), Vector3.forward,
                out var h, 6f, BlockMask);
            Check(label + "_car_blocked", carHit && h.collider.gameObject.layer == NewCityBuilder.LayerProp
                    && h.collider.bounds.max.y >= 0.15f,
                $"hit={carHit} obj={(carHit ? h.collider.gameObject.name : "-")} layer={(carHit ? h.collider.gameObject.layer : -1)} top={(carHit ? h.collider.bounds.max.y : 0f):F2} dist={(carHit ? h.distance : -1f):F2}");
            var go = new GameObject("BenchWalker");
            go.transform.position = new Vector3(cx, 0.05f, doorZ - 4f);
            var cc = go.AddComponent<CharacterController>();
            cc.radius = 0.35f; cc.height = 1.8f; cc.stepOffset = 0.35f;
            cc.center = new Vector3(0, 0.9f, 0);
            Physics.SyncTransforms();
            for (int i = 0; i < 400; i++) cc.Move(new Vector3(0f, -0.03f, 0.05f));
            float zEnd = go.transform.position.z, yEnd = go.transform.position.y;
            Check(label + "_pedestrian_passes", zEnd > doorZ + 2f,
                $"z {doorZ - 4f:F1}->{zEnd:F2} y={yEnd:F2}");
            UnityEngine.Object.DestroyImmediate(go);
        }
        Steps("club_steps", 225f, -365f);
        Steps("pool_steps", 50f, 85f);

        // Stage-4 fix P2: real vehicle-footprint sweeps at the
        // entrance steps -- car box diagonal, moto narrow box, and
        // side-seam offset. All must be stopped by the step riser /
        // door frame before reaching the interior (no clipping in).
        void StepSweep(string label, float cx, float doorZ)
        {
            void Sweep(string kind, Vector3 half, float yawDeg, float xOff)
            {
                var dir = Quaternion.Euler(0f, yawDeg, 0f) * Vector3.forward;
                var start = new Vector3(cx + xOff, 0.45f, doorZ - 7f) - dir * 0f;
                bool hit = Physics.BoxCast(start, half, dir, out var h,
                    Quaternion.Euler(0f, yawDeg, 0f), 9f, BlockMask);
                float hitZ = hit ? h.point.z : 999f;
                Check($"{label}_sweep_{kind}", hit && hitZ < doorZ + 0.5f,
                    $"hit={hit} obj={(hit ? h.collider.gameObject.name : "-")} dist={(hit ? h.distance : -1f):F2} hitZ={hitZ:F2} doorZ={doorZ}");
            }
            Sweep("car_diag30", new Vector3(0.9f, 0.4f, 2.2f), 30f, -1.5f);
            Sweep("car_straight", new Vector3(0.9f, 0.4f, 2.2f), 0f, 0f);
            Sweep("moto", new Vector3(0.35f, 0.4f, 1.0f), 0f, 0f);
            Sweep("moto_diag", new Vector3(0.35f, 0.4f, 1.0f), -25f, 1.2f);
            Sweep("side_seam", new Vector3(0.9f, 0.4f, 2.2f), 0f, 2.6f);
        }
        StepSweep("club_steps", 225f, -365f);
        StepSweep("pool_steps", 50f, 85f);

        // Dancer prefab heights after NormalizeDancerHeight (bind pose).
        foreach (var dn in new[] { "adriana", "alina", "anna", "arianna", "beachbabe",
                                   "cc4girl", "leia", "michelle" })
        {
            var pf = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Models/" + dn + ".fbx");
            if (pf == null) { Check("dancer_height_" + dn, false, "prefab missing"); continue; }
            var d = UnityEngine.Object.Instantiate(pf);
            var spot = new Vector3(0f, 0f, -900f);
            d.transform.position = spot;
            float k = NewCityStage3Venues.NormalizeDancerHeight(d, spot);
            var rr = d.GetComponentsInChildren<Renderer>();
            var bb = rr[0].bounds;
            foreach (var r in rr) bb.Encapsulate(r.bounds);
            float headY = -1f; string headName = "-";
            foreach (var t in d.GetComponentsInChildren<Transform>())
            {
                string ln = t.name.ToLowerInvariant();
                if ((ln.Contains("head") && !ln.Contains("top") && !ln.Contains("end"))
                    && t.position.y > headY) { headY = t.position.y; headName = t.name; }
            }
            report.AppendLine($"DANCER_HEIGHT {dn} k={k:F3} boundsH={bb.size.y:F2} minY={bb.min.y:F2} headBoneY={headY:F2} ({headName})");
            Check("dancer_height_" + dn, bb.size.y > 1.6f && bb.size.y < 1.95f && Mathf.Abs(bb.min.y) < 0.05f,
                $"boundsH={bb.size.y:F2} minY={bb.min.y:F2}");
            UnityEngine.Object.DestroyImmediate(d);
        }

        File.WriteAllText(Path.Combine(OutDir, "probe_report.txt"), report.ToString());
        Debug.Log(report.ToString());

        // ---- frames ----
        Snap(cam, "01_plaza_sculpture_chess_pergola.png", new Vector3(-30, 5f, 52), new Vector3(-75, 1.5f, 78));
        Snap(cam, "02_sculpture_close.png", new Vector3(-40, 2.2f, 58), new Vector3(-51, 2.6f, 69));
        Snap(cam, "03_chess_table.png", new Vector3(-84, 2.0f, 60), new Vector3(-91, 0.8f, 68));
        Snap(cam, "03b_pergola.png", new Vector3(-119, 2.6f, 111), new Vector3(-108, 1.6f, 99));
        // Balcony/AC facade: pick a facade_detail building, shoot its south face.
        Vector3 facC = new Vector3(225, 8, 225); bool facFound = false;
        foreach (var e in res.overhead)
            if (e.name == "facade_detail" && e.bounds.size.x > 18f && e.bounds.center.x > 0
                && e.bounds.center.z > 0 && e.bounds.max.y > 14f)
            { facC = e.bounds.center; facFound = true; break; }
        Debug.Log($"STAGE4 facade frame centre={facC} found={facFound}");
        Snap(cam, "04_balcony_ac_facade.png",
            new Vector3(facC.x - 14f, 3f, facC.z - 42f), new Vector3(facC.x, 9f, facC.z));
        Snap(cam, "05_tree_close.png", new Vector3(-106, 2.0f, 56), new Vector3(-115, 4.2f, 64));
        Snap(cam, "06_terminal_jetbridge.png", new Vector3(980, 4f, -285), new Vector3(1045, 5f, -215));
        // stage-4 fix: head-on from NE so bellows ribs + L1 door
        // contact are both visible in one frame
        Snap(cam, "07_jetbridge_head.png", new Vector3(1050, 5.0f, -238), new Vector3(1033.6f, 4.3f, -246.2f));
        Snap(cam, "07b_catering_gap.png", new Vector3(992, 3.2f, -268), new Vector3(1008, 4.2f, -251));
        Snap(cam, "08_airliner_tail.png", new Vector3(968, 6f, -278), new Vector3(1006, 9f, -248));
        Snap(cam, "09_hangar_door.png", new Vector3(1620, 4f, -448), new Vector3(1620, 8f, -400));
        Snap(cam, "10_barracks.png", new Vector3(1515, 4f, 315), new Vector3(1610, 6f, 368));
        Snap(cam, "11_barracks_hq.png", new Vector3(1525, 4f, 408), new Vector3(1610, 5f, 450));
        Snap(cam, "12_fence_near.png", new Vector3(745, 2.2f, -205), new Vector3(700, 2.0f, -160));
        // stage-4 fix: player height (1.7m), 12m, square-on to the
        // west airport fence (x=700)
        Snap(cam, "12b_fence_player.png", new Vector3(688, 1.7f, -120), new Vector3(700, 1.3f, -120));
        Snap(cam, "13_fence_far.png", new Vector3(560, 4f, -150), new Vector3(950, 3f, -150));
        Snap(cam, "14_south_gate_road.png", new Vector3(1100, 3.5f, -62), new Vector3(1100, 3f, 45));
        Snap(cam, "15_south_patrol_road.png", new Vector3(900, 3.5f, -30), new Vector3(1200, 2.5f, -28));
        Snap(cam, "16_club_interior.png", new Vector3(225, 2.6f, -360), new Vector3(225, 1.8f, -336));
        Snap(cam, "17_club_bar.png", new Vector3(218, 2.2f, -350), new Vector3(207, 1.6f, -350));
        Snap(cam, "18_pool_topdown.png", new Vector3(50, 3.95f, 96.3f), new Vector3(50, 0.91f, 95));
        // stage-4 fix: pocket close-up (brass ring + dark well)
        Snap(cam, "18b_pool_pocket_close.png", new Vector3(51.15f, 1.55f, 95.75f), new Vector3(51.42f, 0.91f, 95.71f));
        // east leaf-card tree + terminal flag (red-dot check)
        Snap(cam, "15b_east_tree.png", new Vector3(941, 1.8f, -38), new Vector3(950, 3.4f, -47));
        Snap(cam, "15c_terminal_flag.png", new Vector3(1028, 3f, -70), new Vector3(1051, 9f, -92));
        Snap(cam, "19_pool_view_adjust_sim.png", new Vector3(50.2f, 2.9f, 95.9f), new Vector3(50.2f, 0.91f, 94.9f));
        Snap(cam, "20_club_entrance_steps.png", new Vector3(225, 1.8f, -376), new Vector3(225, 1.2f, -364));
        Snap(cam, "21_pool_entrance_steps.png", new Vector3(50, 1.8f, 74), new Vector3(50, 1.2f, 86));
        Snap(cam, "22_shop_sign_close.png", new Vector3(-390, 2.3f, 136), new Vector3(-366, 2.9f, 162));
        Snap(cam, "23_airport_sign.png", new Vector3(1150, 3f, -262), new Vector3(1150, 9f, -180));
        Snap(cam, "24_base_sign_gate.png", new Vector3(1100, 3f, -18), new Vector3(1100, 5f, 28));

        // ---- render timing (editor llvmpipe, NOT phone) ----
        var timing = new StringBuilder();
        void TimeView(string label, Vector3 pos, Vector3 look)
        {
            cam.transform.position = pos; cam.transform.LookAt(look);
            var rt = new RenderTexture(1280, 720, 24);
            cam.targetTexture = rt;
            cam.Render(); // warmup
            var sw = System.Diagnostics.Stopwatch.StartNew();
            const int N = 3;
            for (int i = 0; i < N; i++) cam.Render();
            sw.Stop();
            cam.targetTexture = null;
            UnityEngine.Object.DestroyImmediate(rt);
            timing.AppendLine($"RENDER {label} ms_per_frame={sw.Elapsed.TotalMilliseconds / N:F1} drawCalls={UnityStats.drawCalls} tris={UnityStats.triangles} batches={UnityStats.batches}");
        }
        TimeView("plaza_spawn", new Vector3(-93, 3.2f, 75), new Vector3(-38, 3.5f, 72));
        TimeView("street_canyon", new Vector3(3.5f, 2.6f, -320), new Vector3(0, 8, -120));
        TimeView("airport_apron", new Vector3(930, 5f, -330), new Vector3(1120, 6f, -260));
        TimeView("base_barracks", new Vector3(1450, 5f, 250), new Vector3(1620, 6f, 300));
        TimeView("club_interior", new Vector3(225, 2.6f, -360), new Vector3(225, 1.8f, -336));
        TimeView("pool_topdown", new Vector3(50, 3.95f, 96.3f), new Vector3(50, 0.91f, 95));
        File.AppendAllText(Path.Combine(OutDir, "probe_report.txt"), timing.ToString());
        Debug.Log(timing.ToString());
        Debug.Log($"STAGE4_BENCH_DONE fail={fail}");
        if (fail > 0) throw new Exception("stage4 bench failures=" + fail);
    }

    // Fix-round frame refresh only (probes already passed in Run;
    // cab/tree camera tweaks do not touch colliders).
    public static void RunFramesOnly()
    {
        Directory.CreateDirectory(OutDir);
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var sunGo = new GameObject("Sun");
        var sun = sunGo.AddComponent<Light>();
        sun.type = LightType.Directional; sun.intensity = 1.02f;
        sun.shadows = LightShadows.Soft;
        sunGo.transform.rotation = Quaternion.Euler(52f, -32f, 0f);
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
        cam.nearClipPlane = 0.3f; cam.farClipPlane = 2600f; cam.fieldOfView = 55f;
        NewCityBuilder.BuildCity(null);
        var club = NewCityStage3Venues.BuildClubInterior(null);
        var pool = NewCityStage3Venues.BuildPoolInterior(null);
        club.SetActive(true); pool.SetActive(true);
        Physics.SyncTransforms();
        Snap(cam, "07_jetbridge_head.png", new Vector3(1050, 5.0f, -238), new Vector3(1033.6f, 4.3f, -246.2f));
        Snap(cam, "07b_catering_gap.png", new Vector3(992, 3.2f, -268), new Vector3(1008, 4.2f, -251));
        Snap(cam, "12b_fence_player.png", new Vector3(688, 1.7f, -120), new Vector3(700, 1.3f, -120));
        Snap(cam, "15b_east_tree.png", new Vector3(941, 1.8f, -38), new Vector3(950, 3.4f, -47));
        Snap(cam, "15c_terminal_flag.png", new Vector3(1028, 3f, -70), new Vector3(1051, 9f, -92));
        Snap(cam, "18_pool_topdown.png", new Vector3(50, 3.95f, 96.3f), new Vector3(50, 0.91f, 95));
        Snap(cam, "18b_pool_pocket_close.png", new Vector3(51.15f, 1.55f, 95.75f), new Vector3(51.42f, 0.91f, 95.71f));
        Snap(cam, "24_base_sign_gate.png", new Vector3(1100, 3f, -18), new Vector3(1100, 5f, 28));
        Debug.Log("STAGE4_FRAMES_DONE");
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
        Debug.Log("STAGE4_SNAP " + name);
    }
}
