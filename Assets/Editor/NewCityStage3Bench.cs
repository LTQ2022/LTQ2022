using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

// Stage-3 bench: venue door corridors / interior probes + frames.
// -executeMethod NewCityStage3Bench.Run
public static class NewCityStage3Bench
{
    const string OutDir = "/home/hatch/workspace/native_moto/unity_trial/newcity_stage3/bench";
    const int BlockMask = ~(1 << 9);
    const int GroundMask = ~((1 << 9) | (1 << 10));

    public static void Run()
    {
        Directory.CreateDirectory(OutDir);
        NewCityBench.SetupAssets();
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
        report.AppendLine($"STAGE3 meshes={res.meshObjects} tris={res.triangles} colliders={res.colliders} registry={res.registry.Count} clubCols={NewCityStage3Venues.ClubColliderCount} poolCols={NewCityStage3Venues.PoolColliderCount} dancerSpots={NewCityStage3Venues.DancerSpots.Length}");

        // Door corridors: capsule-ish sphere sweep at walker height.
        void Corridor(string name, Vector3 a, Vector3 b, float r = 0.35f)
        {
            int blocked = 0, pts = 0; string first = "";
            float len = Vector3.Distance(a, b);
            for (float d = 0; d <= len; d += 0.5f)
            {
                var p = Vector3.Lerp(a, b, len < 0.01f ? 0 : d / len); p.y = 1.0f;
                pts++;
                foreach (var col in Physics.OverlapSphere(p, r, BlockMask))
                {
                    if (col.bounds.max.y <= 0.4f) continue;
                    blocked++;
                    if (first == "") first = $"{col.gameObject.name} at ({p.x:F1},{p.z:F1}) top={col.bounds.max.y:F1}";
                    break;
                }
            }
            report.AppendLine($"CORRIDOR {name} pts={pts} blocked={blocked} {first}");
        }
        Corridor("club_door_in", new Vector3(225, 0, -374), new Vector3(225, 0, -346));
        Corridor("club_door_wide_L", new Vector3(223.8f, 0, -374), new Vector3(223.8f, 0, -356));
        Corridor("club_door_wide_R", new Vector3(226.2f, 0, -374), new Vector3(226.2f, 0, -356));
        Corridor("pool_door_in", new Vector3(50, 0, 76), new Vector3(50, 0, 92.8f));
        Corridor("pool_door_wide_L", new Vector3(49.1f, 0, 76), new Vector3(49.1f, 0, 90));
        Corridor("pool_door_wide_R", new Vector3(50.9f, 0, 76), new Vector3(50.9f, 0, 90));
        // Interior aisle around pool table
        Corridor("pool_aisle_south", new Vector3(38, 0, 92.5f), new Vector3(62, 0, 92.5f));
        Corridor("club_bar_aisle", new Vector3(212, 0, -362), new Vector3(212, 0, -340));

        // Walls must block (visible wall = collision): rays into walls hit.
        void WallRay(string name, Vector3 from, Vector3 dir, float maxDist)
        {
            bool hit = Physics.Raycast(from, dir, out var h, maxDist, BlockMask);
            report.AppendLine($"WALL {name} hit={hit} dist={(hit ? h.distance : -1f):F2} obj={(hit ? h.collider.gameObject.name : "-")}");
        }
        WallRay("club_south_wall", new Vector3(215, 1.5f, -372), Vector3.forward, 12f);
        WallRay("club_north_wall", new Vector3(225, 1.5f, -345), Vector3.forward, 15f);
        WallRay("pool_south_wall", new Vector3(42, 1.5f, 78), Vector3.forward, 12f);
        WallRay("pool_north_wall", new Vector3(50, 1.5f, 98), Vector3.forward, 12f);

        // Ground inside venues + table top + stage top heights.
        void GroundAt(string name, float x, float z, float fromY = 5f)
        {
            bool hit = Physics.Raycast(new Vector3(x, fromY, z), Vector3.down, out var h, fromY + 2f, GroundMask);
            report.AppendLine($"GROUND {name} hit={hit} y={(hit ? h.point.y : -99f):F3} obj={(hit ? h.collider.gameObject.name : "-")}");
        }
        GroundAt("club_floor", 225, -352);
        GroundAt("club_stage", 225, -338.8f);
        GroundAt("pool_floor", 50, 90);
        GroundAt("pool_table_top", 50, 95, 3f);

        // Dancer spots: no furniture collider overlapping the body column.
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
        report.AppendLine($"DANCER_SPOTS blocked={spotBlocked}/{NewCityStage3Venues.DancerSpots.Length}");

        File.WriteAllText(Path.Combine(OutDir, "probe_report.txt"), report.ToString());
        Debug.Log(report.ToString());

        Snap(cam, "s3_01_club_exterior.png", new Vector3(225, 2.2f, -384), new Vector3(225, 3.5f, -365));
        Snap(cam, "s3_02_club_doorway.png", new Vector3(225, 1.7f, -368), new Vector3(225, 1.6f, -340));
        Snap(cam, "s3_03_club_interior.png", new Vector3(225, 2.6f, -360), new Vector3(225, 1.8f, -336));
        Snap(cam, "s3_04_club_stage.png", new Vector3(216, 2.2f, -346), new Vector3(228, 1.6f, -338));
        Snap(cam, "s3_05_pool_exterior.png", new Vector3(50, 2.2f, 68), new Vector3(50, 3f, 85));
        Snap(cam, "s3_06_pool_interior.png", new Vector3(50, 2.4f, 87), new Vector3(50, 1.2f, 98));
        Snap(cam, "s3_07_pool_table_top.png", new Vector3(50, 3.35f, 96.18f), new Vector3(50, 0.91f, 95));
        Debug.Log("STAGE3_BENCH_DONE");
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
        Object.DestroyImmediate(tex);
        Object.DestroyImmediate(rt);
        Debug.Log("STAGE3_SNAP " + name);
    }
}
