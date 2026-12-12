using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

// Stage-2 bench: airport/base/east-runway probes + acceptance frames.
// -executeMethod NewCityStage2Bench.Run
public static class NewCityStage2Bench
{
    const string OutDir = "/home/hatch/workspace/native_moto/unity_trial/newcity_stage2/bench";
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
        QualitySettings.shadowCascades = 4;
        var camGo = new GameObject("BenchCam");
        var cam = camGo.AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.55f, 0.72f, 0.90f);
        cam.nearClipPlane = 0.3f; cam.farClipPlane = 2600f; cam.fieldOfView = 55f;

        var res = NewCityBuilder.BuildCity(null);
        Physics.SyncTransforms();
        var report = new StringBuilder();
        report.AppendLine($"STAGE2 meshes={res.meshObjects} tris={res.triangles} colliders={res.colliders} materials={res.materials} registry={res.registry.Count} overhead={res.overhead.Count}");

        // Ground void scan over east land + city (5m grid).
        int voidCount = 0, groundPts = 0;
        for (float x = -455; x <= 1985; x += 5f)
            for (float z = -705; z <= 865; z += 5f)
            {
                if (z < -700f) continue;              // sea
                if (x < 450f && z > 490f) continue;   // outside map NW
                groundPts++;
                if (!Physics.Raycast(new Vector3(x, 60f, z), Vector3.down, out var hit, 70f, GroundMask)
                    || hit.point.y < -0.5f)
                    voidCount++; // reserve base (-1) / sea count as void on land
            }
        report.AppendLine($"GROUND_SCAN pts={groundPts} void={voidCount}");

        // Corridor clearance: sphere r=0.9 at y=1.2 along routes; any
        // non-ground collider whose top > 0.4m is a blocker.
        void Corridor(string name, Vector3 a, Vector3 b, float step = 4f)
        {
            int blocked = 0, pts = 0; string first = "";
            float len = Vector3.Distance(a, b);
            for (float d = 0; d <= len; d += step)
            {
                var p = Vector3.Lerp(a, b, len < 0.01f ? 0 : d / len); p.y = 1.2f;
                pts++;
                foreach (var col in Physics.OverlapSphere(p, 0.9f, BlockMask))
                {
                    if (col.bounds.max.y <= 0.4f) continue;
                    blocked++;
                    if (first == "") first = $"{col.gameObject.name} at ({p.x:F0},{p.z:F0}) top={col.bounds.max.y:F1}";
                    break;
                }
            }
            report.AppendLine($"CORRIDOR {name} pts={pts} blocked={blocked} {first}");
        }
        // Ring road + avenues
        Corridor("ring_road", new Vector3(580, 0, -610), new Vector3(580, 0, 850));
        Corridor("avenue_base_west", new Vector3(460, 0, 300), new Vector3(760, 0, 300));
        Corridor("avenue_airport", new Vector3(460, 0, -150), new Vector3(940, 0, -150));
        Corridor("coastal_road", new Vector3(-450, 0, -650), new Vector3(1900, 0, -650));
        // Runways / taxi routes (plane centreline + wingtip offsets checked separately in report)
        Corridor("airport_runway", new Vector3(760, 0, -500), new Vector3(1720, 0, -500));
        Corridor("east_runway", new Vector3(1900, 0, -590), new Vector3(1900, 0, 790));
        Corridor("fighter_taxi", new Vector3(1520, 0, 660), new Vector3(1900, 0, 660));
        Corridor("airliner_taxi", new Vector3(1200, 0, -300), new Vector3(1900, 0, -300));
        Corridor("base_south_gate", new Vector3(1100, 0, -30), new Vector3(1100, 0, 160));
        // Gate clear widths: scan across gate lines at y=1.2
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
            report.AppendLine($"GATE {name} pts={pts} blocked={blocked}");
        }
        Gate("base_east_70m", new Vector3(1780, 0, 626), new Vector3(1780, 0, 694));
        Gate("airport_east_70m", new Vector3(1780, 0, -334), new Vector3(1780, 0, -266));
        Gate("base_west", new Vector3(700, 0, 294), new Vector3(700, 0, 306));
        Gate("base_south", new Vector3(1094, 0, 20), new Vector3(1106, 0, 20));

        File.WriteAllText(Path.Combine(OutDir, "probe_report.txt"), report.ToString());
        Debug.Log(report.ToString());

        // Acceptance frames (player-ish heights + a few elevated).
        Snap(cam, "s2_01_terminal.png", new Vector3(1150, 3f, -260), new Vector3(1150, 8f, -150));
        Snap(cam, "s2_02_apron_airliners.png", new Vector3(930, 5f, -330), new Vector3(1120, 6f, -260));
        Snap(cam, "s2_03_airport_runway.png", new Vector3(780, 3f, -500), new Vector3(1400, 2f, -500));
        Snap(cam, "s2_04_tower_hangar.png", new Vector3(1450, 4f, -300), new Vector3(1620, 18f, -260));
        Snap(cam, "s2_05_airport_east_gate.png", new Vector3(1650, 4f, -300), new Vector3(1900, 3f, -300));
        Snap(cam, "s2_06_east_runway_south.png", new Vector3(1900, 4f, -560), new Vector3(1900, 2f, 200));
        Snap(cam, "s2_07_base_west_gate.png", new Vector3(620, 3f, 300), new Vector3(760, 4f, 300));
        Snap(cam, "s2_08_helipad.png", new Vector3(790, 4f, 590), new Vector3(880, 3f, 660));
        Snap(cam, "s2_09_fighters.png", new Vector3(1400, 4f, 660), new Vector3(1560, 4f, 660));
        Snap(cam, "s2_10_base_east_gate.png", new Vector3(1650, 4f, 660), new Vector3(1900, 3f, 660));
        Snap(cam, "s2_11_hangars.png", new Vector3(1220, 4f, 300), new Vector3(1220, 8f, 180));
        Snap(cam, "s2_12_barracks_training.png", new Vector3(1450, 5f, 250), new Vector3(1620, 6f, 250));
        Snap(cam, "s2_13_mil_parking.png", new Vector3(820, 4f, 230), new Vector3(790, 2f, 120));
        Snap(cam, "s2_14_ring_road.png", new Vector3(580, 4f, -60), new Vector3(580, 3f, 300));
        Snap(cam, "s2_15_coastal.png", new Vector3(1000, 4f, -640), new Vector3(1400, 1f, -720));
        Snap(cam, "s2_18_fighter_close.png", new Vector3(1495, 3f, 585), new Vector3(1525, 2.5f, 612));
        Snap(cam, "s2_19_truck_close.png", new Vector3(758, 2.2f, 118), new Vector3(772, 1.6f, 134));
        Snap(cam, "s2_20_helipad_close.png", new Vector3(828, 3f, 618), new Vector3(862, 1f, 652));
        Snap(cam, "s2_21_base_gate_close.png", new Vector3(672, 2.4f, 300), new Vector3(702, 3.4f, 300));
        Snap(cam, "s2_22_east_gates.png", new Vector3(1700, 6f, 600), new Vector3(1800, 6f, 665));
        RenderSettings.fog = false; cam.nearClipPlane = 300f;
        Snap(cam, "s2_16_topdown_east.png", new Vector3(1250, 1900, 100), new Vector3(1250, 0, 100), 1280, 1280);
        Snap(cam, "s2_17_topdown_all.png", new Vector3(720, 2400, 60), new Vector3(720, 0, 60), 1600, 1100);
        Debug.Log("STAGE2_BENCH_DONE");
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
        Debug.Log("STAGE2_SNAP " + name);
    }
}
