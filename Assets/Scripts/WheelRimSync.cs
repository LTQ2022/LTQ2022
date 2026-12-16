using System.Collections.Generic;
using UnityEngine;

// Rolls-Royce Wraith / Dawn fix: the tyre (Wheel_XX pivot) turns and spins, but the
// rim is skinned to the model's own hub bones (hubLF/hubRF/...) and the centre caps
// (Cap_XX) are separate nodes, so on lock the tyre turned while the rim stayed straight
// and poked out of it. This makes every hub bone follow its wheel pivot exactly
// (steer + spin), and the caps follow the steer only: real Rolls-Royce centre caps are
// weighted and stay upright while the wheel rolls.
//
// Hook (one line, Rabbit, GameMain.MakeVehicle, right after v.RegisterWheels()):
//     WheelRimSync.Attach(v.visual);
// Safe on any car: it only acts on hub*/Cap_* nodes it finds next to a wheel pivot.
public class WheelRimSync : MonoBehaviour
{
    class Link { public Transform pivot, node; public Quaternion offset; public Vector3 axle0; public Quaternion capRot0; public bool cap; }
    readonly List<Link> links = new List<Link>();

    public static WheelRimSync Attach(Transform visual)
    {
        if (visual == null) return null;
        var s = visual.GetComponent<WheelRimSync>() ?? visual.gameObject.AddComponent<WheelRimSync>();
        s.Build(visual);
        return s;
    }

    void Build(Transform visual)
    {
        links.Clear();
        var pivots = new List<Transform>();
        foreach (var n in new[] { "Wheel_FL", "Wheel_FR", "Wheel_RL", "Wheel_RR" })
        {
            var p = Find(visual, n);
            if (p != null) pivots.Add(p);
        }
        if (pivots.Count == 0) return;
        var all = visual.GetComponentsInChildren<Transform>(true);
        foreach (var t in all)
        {
            string nm = t.name.ToLowerInvariant();
            bool hub = nm.StartsWith("hub");
            bool cap = nm.StartsWith("cap_") || nm.StartsWith("capmesh_");
            if (!hub && !cap) continue;
            // nearest wheel pivot, and only when the node is not already inside its hierarchy
            Transform best = null; float bd = 0.6f;
            foreach (var p in pivots)
            {
                float d = Vector3.Distance(t.position, p.position);
                if (d < bd) { bd = d; best = p; }
            }
            if (best == null || t.IsChildOf(best) || best.IsChildOf(t)) continue;
            // a cap under another cap node is moved by its parent
            if (cap && t.parent != null && t.parent.name.ToLowerInvariant().StartsWith("cap")) continue;
            var l = new Link { pivot = best, node = t, cap = cap };
            l.offset = Quaternion.Inverse(best.rotation) * t.rotation;
            l.axle0 = Quaternion.Inverse(visual.rotation) * (best.rotation * Vector3.right);
            l.capRot0 = Quaternion.Inverse(visual.rotation) * t.rotation;
            links.Add(l);
        }
        Debug.Log("RIMSYNC " + visual.name + " links=" + links.Count);
    }

    void LateUpdate()
    {
        var vr = transform.rotation;
        foreach (var l in links)
        {
            if (l.pivot == null || l.node == null) continue;
            if (!l.cap) { l.node.rotation = l.pivot.rotation * l.offset; continue; }
            // caps: steer with the wheel, never roll
            Vector3 axleNow = Quaternion.Inverse(vr) * (l.pivot.rotation * Vector3.right);
            axleNow.y = 0f; var a0 = l.axle0; a0.y = 0f;
            if (axleNow.sqrMagnitude < 1e-6f || a0.sqrMagnitude < 1e-6f) continue;
            var steer = Quaternion.FromToRotation(a0.normalized, axleNow.normalized);
            l.node.rotation = vr * steer * l.capRot0;
        }
    }

    static Transform Find(Transform t, string n)
    {
        if (t.name == n) return t;
        for (int i = 0; i < t.childCount; i++) { var r = Find(t.GetChild(i), n); if (r != null) return r; }
        return null;
    }
}
