using System.Collections.Generic;
using UnityEngine;

// =====================================================================
// 路人 PedestrianSystem (ai2-traffic, 2026-12-15).
// People walking on the 深城 sidewalks around the player (never the whole
// map): each walks one sidewalk block (between two junctions) and back at
// 1.2-1.6 m/s, real human pace, using the game's own character models and
// Walk animation (NpcWalker). Spawned 35-160 m away, despawned beyond 200 m.
// Traffic stops for anyone standing in the road (TrafficSystem asks
// PedestrianSystem.BlockingAhead).
//
// WIRING (Rabbit, GameMain): after the 深城 map is built
//   PedestrianSystem.EnsureFor(playerTransform, prefabs)   prefabs = the street-clothes
//   characters (e.g. leiaPrefab, michellePrefab and the dressed extraDancerPrefabs);
//   PedestrianSystem.SetPlayer(t) on car/walk switch; PedestrianSystem.Shutdown() on leaving.
//   Count: PedestrianSettings.Count (0..60, default 24).
// =====================================================================
public static class PedestrianSettings
{
    public static int Count
    {
        get { return Mathf.Clamp(PlayerPrefs.GetInt("peds_count", 24), 0, 60); }
        set { PlayerPrefs.SetInt("peds_count", Mathf.Clamp(value, 0, 60)); PlayerPrefs.Save(); }
    }
}

public class PedestrianSystem : MonoBehaviour
{
    public static PedestrianSystem Instance { get; private set; }

    const float SpawnMin = 35f, SpawnMax = 160f, Despawn = 200f;
    Transform player;
    GameObject[] prefabs;
    readonly List<Vector3[]> walks = new List<Vector3[]>();   // sidewalk segments (2 points)
    readonly List<NpcWalker> peds = new List<NpcWalker>();
    float timer;
    bool built;

    public static PedestrianSystem EnsureFor(Transform playerTransform, GameObject[] characterPrefabs)
    {
        if (Instance == null) Instance = new GameObject("PedestrianSystem").AddComponent<PedestrianSystem>();
        Instance.player = playerTransform;
        var ok = new List<GameObject>();
        if (characterPrefabs != null)
            foreach (var p in characterPrefabs)
            {
                if (p == null) continue;
                var n = p.name.ToLowerInvariant();
                if (n.Contains("bikini") || n.Contains("beach") || n.Contains("sexy") || n.Contains("bunny") || n.Contains("seated") || n.Contains("sit")) continue;
                ok.Add(p);
            }
        Instance.prefabs = ok.ToArray();
        return Instance;
    }

    public static void SetPlayer(Transform t) { if (Instance != null) Instance.player = t; }

    public static void Shutdown()
    {
        if (Instance == null) return;
        Destroy(Instance.gameObject);
        Instance = null;
    }

    void OnDestroy() { if (Instance == this) Instance = null; }

    // Anyone standing in a car's path (corridor ahead of pos along fwd)? Returns the free distance.
    public static float BlockingAhead(Vector3 pos, Vector3 fwd, float halfWidth, float range)
    {
        if (Instance == null) return float.MaxValue;
        float best = float.MaxValue;
        foreach (var p in Instance.peds)
        {
            if (p == null) continue;
            var rel = p.transform.position - pos; rel.y = 0f;
            float a = Vector3.Dot(rel, fwd);
            if (a <= 0f || a > range) continue;
            var right = new Vector3(fwd.z, 0f, -fwd.x);
            if (Mathf.Abs(Vector3.Dot(rel, right)) > halfWidth + 0.5f) continue;
            if (a < best) best = a;
        }
        return best;
    }

    void Build()
    {
        built = true;
        var ta = Resources.Load<TextAsset>("Shenzhen/sz_traffic_roads");
        if (ta == null) return;
        var roads = new List<float[]>();   // alongX(1/0), c, a0, a1, hw
        foreach (var raw in ta.text.Split('\n'))
        {
            var l = raw.Trim();
            if (l.Length == 0 || l[0] != 'R') continue;
            var p = l.Split(' ');
            if (p.Length < 9 || p[2] == "EX") continue;   // no sidewalks on the expressway
            roads.Add(new[] { p[3] == "x" ? 1f : 0f, F(p[4]), F(p[5]), F(p[6]), F(p[7]) });
        }
        foreach (var r in roads)
        {
            var cuts = new List<float> { r[2], r[3] };
            foreach (var o in roads)
                if (o[0] != r[0] && r[2] <= o[1] && o[1] <= r[3] && o[2] <= r[1] && r[1] <= o[3]) cuts.Add(o[1]);
            cuts.Sort();
            float off = r[4] + 1.6f;                       // middle of the sidewalk beyond the kerb
            for (int i = 0; i + 1 < cuts.Count; i++)
            {
                float u0 = cuts[i] + 12f, u1 = cuts[i + 1] - 12f;  // stop short of the crossings
                if (u1 - u0 < 15f) continue;
                for (int side = -1; side <= 1; side += 2)
                {
                    float lat = r[1] + side * off;
                    var a = r[0] > 0.5f ? new Vector3(u0, 0f, lat) : new Vector3(lat, 0f, u0);
                    var b = r[0] > 0.5f ? new Vector3(u1, 0f, lat) : new Vector3(lat, 0f, u1);
                    walks.Add(new[] { a, b });
                }
            }
        }
        Debug.Log("PEDS sidewalks=" + walks.Count + " prefabs=" + (prefabs != null ? prefabs.Length : 0));
    }

    static float F(string s) { return float.Parse(s, System.Globalization.CultureInfo.InvariantCulture); }

    void Update()
    {
        if (player == null || prefabs == null || prefabs.Length == 0) return;
        if (!built) Build();
        if (walks.Count == 0) return;
        var pp = player.position;
        for (int i = peds.Count - 1; i >= 0; i--)
        {
            var p = peds[i];
            if (p == null) { peds.RemoveAt(i); continue; }
            var d = p.transform.position - pp; d.y = 0f;
            if (d.magnitude > Despawn) { Destroy(p.gameObject); peds.RemoveAt(i); }
        }
        timer -= Time.deltaTime;
        if (timer > 0f || peds.Count >= PedestrianSettings.Count) return;
        timer = 0.25f;
        // a sidewalk near the player, a point on it out of the player's face
        for (int tries = 0; tries < 8; tries++)
        {
            var w = walks[Random.Range(0, walks.Count)];
            float t = Random.value;
            var pos = Vector3.Lerp(w[0], w[1], t);
            var dd = pos - pp; dd.y = 0f;
            float d = dd.magnitude;
            if (d < SpawnMin || d > SpawnMax) continue;
            var cam = Camera.main;
            if (cam != null && d < 80f)
            {
                var vp = cam.WorldToViewportPoint(pos + Vector3.up);
                if (vp.z > 0f && vp.x > -0.05f && vp.x < 1.05f && vp.y > -0.05f && vp.y < 1.05f) continue;
            }
            Spawn(w, t);
            return;
        }
    }

    void Spawn(Vector3[] w, float t)
    {
        var prefab = prefabs[Random.Range(0, prefabs.Length)];
        var go = new GameObject("Ped");
        go.transform.SetParent(transform, false);
        var visual = Instantiate(prefab);
        visual.transform.SetParent(go.transform, false);
        visual.transform.localPosition = new Vector3(0f, 0.097f, 0f);
        GameMain.EnsureController(visual);
        GameMain.FixTextures(visual, true);
        float sc = Random.Range(0.95f, 1.04f);
        go.transform.localScale = new Vector3(sc, sc, sc);
        // sidewalk height: probe the ground under both ends
        var path = new Vector3[2];
        for (int i = 0; i < 2; i++)
        {
            var p = w[i];
            RaycastHit hit;
            if (Physics.Raycast(p + Vector3.up * 5f, Vector3.down, out hit, 12f, 1 << 11, QueryTriggerInteraction.Ignore)) p.y = hit.point.y + 0.1f;
            else p.y = 0.25f;
            path[i] = p;
        }
        if (Random.value < 0.5f) { var tmp = path[0]; path[0] = path[1]; path[1] = tmp; }
        float len = Vector3.Distance(path[0], path[1]);
        var walker = go.AddComponent<NpcWalker>();
        walker.Setup(path, Random.Range(1.2f, 1.6f), t * len);
        peds.Add(walker);
    }
}
