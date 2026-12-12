using UnityEngine;

// Port of Godot phase-1 npc.gd: walks a closed polyline loop at fixed speed,
// smooth corner turning, Walk clip speed scaled to speed/1.9.
public class NpcWalker : MonoBehaviour
{
    Vector3[] path;
    float speed = 1.4f;
    float dist = 0f;
    float totalLen = 0f;
    Animator anim;
    string walkClipState = "Walk";
    string curAnimState = "";
    const float WalkRefSpeed = 1.9f;

    // Transition ONLY on an actual state change. The previous code called
    // CrossFade every frame while GetCurrentAnimatorStateInfo still reported
    // the outgoing state during the fade, so the fade restarted forever and
    // the Walk clip never advanced — NPCs glided with frozen legs (user
    // phone report 2026-12-09 12:13).
    void SetAnim(string state)
    {
        if (anim == null || curAnimState == state) return;
        curAnimState = state;
        anim.CrossFade(state, 0.15f);
    }

    public string BenchStateName()
    {
        if (anim == null) return "none";
        var st = anim.GetCurrentAnimatorStateInfo(0);
        return st.IsName("Walk") ? "Walk" : st.IsName("Idle") ? "Idle" : "other";
    }

    public float BenchNormTime()
    {
        if (anim == null) return -1f;
        return anim.GetCurrentAnimatorStateInfo(0).normalizedTime;
    }

    public void Repath(Vector3[] pPath, float pOffset)
    {
        Setup(pPath, speed, pOffset);
    }

    public static readonly Vector3[] DefaultLoop =
    {
        new Vector3(5.6f, 0.1f, 5.6f),
        new Vector3(-5.6f, 0.1f, 5.6f),
        new Vector3(-5.6f, 0.1f, -5.6f),
        new Vector3(5.6f, 0.1f, -5.6f),
    };

    public void Setup(Vector3[] pPath, float pSpeed, float pOffset)
    {
        path = pPath;
        speed = Mathf.Clamp(pSpeed, 0f, 4f);
        totalLen = 0f;
        for (int i = 0; i < path.Length; i++)
        {
            var a = path[i]; var b = path[(i + 1) % path.Length];
            totalLen += Vector2.Distance(new Vector2(a.x, a.z), new Vector2(b.x, b.z));
        }
        dist = Mathf.Repeat(pOffset, Mathf.Max(totalLen, 0.01f));
        anim = GetComponentInChildren<Animator>();
        curAnimState = "";
        PlaceAt(dist);
        SetAnim(speed > 0.05f ? walkClipState : "Idle");
    }

    void PlaceAt(float d)
    {
        if (path == null || totalLen <= 0f) return;
        float acc = 0f;
        for (int i = 0; i < path.Length; i++)
        {
            var a = path[i]; var b = path[(i + 1) % path.Length];
            float seg = Vector2.Distance(new Vector2(a.x, a.z), new Vector2(b.x, b.z));
            if (d <= acc + seg || i == path.Length - 1)
            {
                float t = seg > 0f ? (d - acc) / seg : 0f;
                transform.position = Vector3.Lerp(a, b, t) + new Vector3(0f, -0.01f, 0f);
                var dir = b - a; dir.y = 0f;
                if (dir.sqrMagnitude > 0.001f)
                    transform.rotation = Quaternion.LookRotation(dir.normalized, Vector3.up);
                return;
            }
            acc += seg;
        }
    }

    void Update()
    {
        if (path == null || totalLen <= 0f) return;
        if (speed > 0.05f)
        {
            dist = Mathf.Repeat(dist + speed * Time.deltaTime, totalLen);
            PlaceAt(dist);
            SetAnim(walkClipState);
            if (anim != null) anim.speed = speed / WalkRefSpeed;
        }
        else
        {
            SetAnim("Idle");
            if (anim != null) anim.speed = 1f;
        }
    }

    // Factory mirroring npc.gd make_npcs: deterministic seed, tints, half reversed.
    public static NpcWalker[] MakeNpcs(Transform parent, GameObject charPrefab, int count = 4)
    {
        var result = new NpcWalker[count];
        var path = DefaultLoop;
        float perimeter = 0f;
        for (int i = 0; i < path.Length; i++)
        {
            var a = path[i]; var b = path[(i + 1) % path.Length];
            perimeter += Vector2.Distance(new Vector2(a.x, a.z), new Vector2(b.x, b.z));
        }
        var rng = new System.Random(20261208);
        var tints = new[]
        {
            new Color(1.00f, 1.00f, 1.00f), new Color(0.92f, 0.94f, 1.05f),
            new Color(1.06f, 0.98f, 0.90f), new Color(0.95f, 1.03f, 0.96f),
            new Color(1.03f, 0.95f, 1.08f), new Color(0.90f, 0.90f, 0.94f),
        };
        for (int i = 0; i < count; i++)
        {
            var go = new GameObject("NPC_" + (i + 1).ToString("00"));
            go.transform.SetParent(parent, false);
            var visual = Object.Instantiate(charPrefab);
            visual.transform.SetParent(go.transform, false);
            visual.transform.localPosition = new Vector3(0f, 0.097f, 0f);   // soles sit 0.097 below origin (see GameMain)
            GameMain.EnsureController(visual);
            GameMain.FixTextures(visual, true);
            float s = 0.96f + (float)rng.NextDouble() * 0.08f;
            go.transform.localScale = new Vector3(s, s, s);
            GameMain.ApplyTint(visual, tints[i % tints.Length]);
            var myPath = path;
            if (i % 2 == 1)
            {
                myPath = new Vector3[path.Length];
                for (int j = 0; j < path.Length; j++) myPath[j] = path[path.Length - 1 - j];
            }
            float speed = 1.2f + (float)rng.NextDouble() * 0.6f;
            float phase = (i % 2 == 1) ? 0.5f : 0f;
            float offset = perimeter * (i + phase) / count;
            var walker = go.AddComponent<NpcWalker>();
            walker.Setup(myPath, speed, offset);
            result[i] = walker;
        }
        Debug.Log("NPC_COUNT " + count);
        return result;
    }
}
