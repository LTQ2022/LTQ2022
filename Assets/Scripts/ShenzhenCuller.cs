using System.Collections.Generic;
using UnityEngine;

// Distance culling for the Shenzhen map's small-detail renderers (trees,
// lamps, markings, houses, rails). Big structures (towers, decks, roads)
// are never culled here; the camera far clip handles them. Checks a slice
// of renderers each frame so the cost stays flat.
public class ShenzhenCuller : MonoBehaviour
{
    public readonly List<Renderer> renderers = new List<Renderer>();
    public readonly List<float> cullDist = new List<float>();
    int cursor;

    public void Add(Renderer r, float dist)
    {
        if (r == null) return;
        renderers.Add(r);
        cullDist.Add(dist);
    }

    // Near/far LOD cells (building models): within 'dist' of the cell the model
    // renderers show and the procedural stand-ins hide; beyond it the reverse.
    // ~100 cells, all checked every frame (cheap), 25 m hysteresis.
    class Lod
    {
        public Bounds bounds;
        public float dist;
        public Renderer[] near, far;
        public int state = -1;
    }
    readonly List<Lod> lods = new List<Lod>();

    public void AddLod(Bounds bounds, List<Renderer> near, List<Renderer> far, float dist)
    {
        var l = new Lod { bounds = bounds, dist = dist, near = near.ToArray(), far = far.ToArray() };
        lods.Add(l);
        ApplyLod(l, 0);     // start far (cheap) until the first Update sees the camera
    }

    static void ApplyLod(Lod l, int st)
    {
        l.state = st;
        bool nearOn = st == 1;
        for (int i = 0; i < l.near.Length; i++) if (l.near[i] != null) l.near[i].enabled = nearOn;
        for (int i = 0; i < l.far.Length; i++) if (l.far[i] != null) l.far[i].enabled = !nearOn;
    }

    void Update()
    {
        var cam = Camera.main;
        if (cam == null) return;
        Vector3 p = cam.transform.position;
        for (int i = 0; i < lods.Count; i++)
        {
            var l = lods[i];
            float d2 = l.bounds.SqrDistance(p);
            if (l.state != 1 && d2 < l.dist * l.dist) ApplyLod(l, 1);
            else if (l.state != 0 && d2 > (l.dist + 25f) * (l.dist + 25f)) ApplyLod(l, 0);
        }
        int n = renderers.Count;
        if (n == 0) return;
        int budget = Mathf.Min(n, 48);
        for (int k = 0; k < budget; k++)
        {
            if (cursor >= n) cursor = 0;
            var r = renderers[cursor];
            if (r != null)
            {
                float d = cullDist[cursor];
                bool on = r.bounds.SqrDistance(p) < d * d;
                if (r.enabled != on) r.enabled = on;
            }
            cursor++;
        }
    }
}
