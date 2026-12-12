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

    void Update()
    {
        int n = renderers.Count;
        if (n == 0) return;
        var cam = Camera.main;
        if (cam == null) return;
        Vector3 p = cam.transform.position;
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
