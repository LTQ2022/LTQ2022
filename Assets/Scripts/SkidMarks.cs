using UnityEngine;

// P5 (2026-12-11): drift / burnout tyre marks.
//
// Web reference (moto_work play.html driftFx/addMark): one centre-rear
// ribbon, half-width 0.07+0.03k, black alpha 0.62, ring buffer of
// 260 (mobile) / 520 quads, a segment every 0.25 m while
// (drift && |slip|>0.15) || burn>0.3, burnout stamps in place.
// This port keeps that behaviour's thresholds/feel but upgrades the
// geometry to the P5 spec: one ribbon per slipping wheel at the
// measured tyre width, per-vertex alpha from slip intensity, cross
// sections projected onto the probed ground plane (slope / deck
// conforming), a single pooled mesh (1 draw call) with a hard
// segment cap per quality preset and time fade-out. The oldest
// segment is overwritten ring-style, exactly like the web version,
// so cost is bounded no matter how long the player drifts.
public class SkidMarks : MonoBehaviour
{
    public const int MaxSegments = 3600;          // 画质 cap; arrays sized once
    public int Capacity { get; private set; } = 2400;
    public int Count { get; private set; } = 0;   // live segments in the ring
    public long TotalEmitted { get; private set; } = 0;
    public float LifeSeconds = 45f;               // full-alpha lifetime
    public float FadeSeconds = 12f;               // then fade to nothing
    public float MinStep = 0.22f;                 // metres between cross sections
    // Segment kinds (bench diagnostics + tail assertions): a tail
    // CAP quad must never be mistaken for a naturally feathered
    // ribbon end, and a burnout STAMP quad is not ribbon chain.
    public const int KindRibbon = 0;
    public const int KindStamp = 1;
    public const int KindCap = 2;
    public const int KindTest = 3;

    Mesh mesh;
    MeshRenderer rend;
    // Interleaved vertex struct so one quad can be uploaded with
    // SetVertexBufferData(data, src, dst, 4). (Mesh.SetVertices with
    // start/length TRUNCATES the mesh to `length` verts -- proven by
    // the first P5 bench: only the last quad ever rendered.)
    struct Vtx { public Vector3 pos; public Color32 col; public Vector2 uv; }
    readonly Vtx[] vtx = new Vtx[MaxSegments * 4];
    readonly float[] vertAlpha = new float[MaxSegments * 4];
    readonly float[] birth = new float[MaxSegments];
    readonly int[] segKind = new int[MaxSegments];
    readonly string[] segWheel = new string[MaxSegments];
    int head = 0;                                  // next ring slot to write
    float fadeCheckT = 0f;

    public bool ShaderOk { get; private set; } = false;
    public bool RendererEnabled => rend != null && rend.enabled;
    public int RenderQueue => rend != null && rend.sharedMaterial != null
        ? rend.sharedMaterial.renderQueue : -1;

    void Awake()
    {
        var mf = gameObject.AddComponent<MeshFilter>();
        rend = gameObject.AddComponent<MeshRenderer>();
        mesh = new Mesh { name = "SkidMarks" };
        mesh.MarkDynamic();
        mesh.SetVertexBufferParams(MaxSegments * 4,
            new UnityEngine.Rendering.VertexAttributeDescriptor(
                UnityEngine.Rendering.VertexAttribute.Position,
                UnityEngine.Rendering.VertexAttributeFormat.Float32, 3),
            new UnityEngine.Rendering.VertexAttributeDescriptor(
                UnityEngine.Rendering.VertexAttribute.Color,
                UnityEngine.Rendering.VertexAttributeFormat.UNorm8, 4),
            new UnityEngine.Rendering.VertexAttributeDescriptor(
                UnityEngine.Rendering.VertexAttribute.TexCoord0,
                UnityEngine.Rendering.VertexAttributeFormat.Float32, 2));
        mesh.SetVertexBufferData(vtx, 0, 0, vtx.Length);
        var idx = new int[MaxSegments * 6];
        for (int i = 0; i < MaxSegments; i++)
        {
            int a = i * 4, o = i * 6;
            idx[o] = a; idx[o + 1] = a + 1; idx[o + 2] = a + 2;
            idx[o + 3] = a + 1; idx[o + 4] = a + 3; idx[o + 5] = a + 2;
        }
        mesh.SetIndexBufferParams(idx.Length, UnityEngine.Rendering.IndexFormat.UInt32);
        mesh.SetIndexBufferData(idx, 0, 0, idx.Length);
        mesh.bounds = new Bounds(Vector3.zero, new Vector3(4000f, 400f, 4000f));
        mf.sharedMesh = mesh;
        var sh = Shader.Find("Custom/SkidMark");
        ShaderOk = sh != null;
        if (sh == null) sh = Shader.Find("Sprites/Default");
        var mat = new Material(sh);
        // P5c: 3050, ABOVE the map's alpha-blend chunks (queue 3000,
        // ZWrite off -- ApplyMapTruth blend path). At 2950 the slope /
        // deck surface chunks drew AFTER the marks and blended over
        // them with alpha~1, erasing the strips entirely (P5b 07/08
        // frames: no marks on the wooden ramp / deck while the same
        // segments showed on opaque street). Marks are road paint:
        // they belong on top of the road surface, blend chunk or not.
        mat.renderQueue = 3050;
        rend.sharedMaterial = mat;
        rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        rend.receiveShadows = false;
        rend.enabled = false;
        ApplyDrawCount();
    }

    // Quality presets: 流畅 gets a smaller pool, longer steps and a
    // shorter life (marks vanish sooner, fewer verts uploaded);
    // 画质 the full pool. Custom (3) rides the balanced tier.
    public void SetPreset(int preset)
    {
        int cap = preset == 0 ? 900 : preset == 2 ? MaxSegments : 2400;
        MinStep = preset == 0 ? 0.34f : 0.22f;
        LifeSeconds = preset == 0 ? 22f : preset == 2 ? 70f : 45f;
        FadeSeconds = preset == 0 ? 8f : 12f;
        SetCapacity(cap);
    }

    public void SetCapacity(int cap)
    {
        cap = Mathf.Clamp(cap, 64, MaxSegments);
        if (cap == Capacity) return;
        if (Count > 0)
        {
            // Compact the live ring in chronological order (keeping
            // only the newest `cap` when shrinking) so the live set
            // always occupies the slot prefix the draw count covers.
            int keep = Mathf.Min(Count, cap);
            int drop = Count - keep;
            var tv = new Vtx[keep * 4]; var ta = new float[keep * 4];
            var tb = new float[keep]; var tk = new int[keep];
            var tw = new string[keep];
            for (int i = 0; i < keep; i++)
            {
                int src = Slot(drop + i);
                System.Array.Copy(vtx, src * 4, tv, i * 4, 4);
                System.Array.Copy(vertAlpha, src * 4, ta, i * 4, 4);
                tb[i] = birth[src]; tk[i] = segKind[src]; tw[i] = segWheel[src];
            }
            System.Array.Copy(tv, vtx, keep * 4);
            System.Array.Copy(ta, vertAlpha, keep * 4);
            System.Array.Copy(tb, birth, keep);
            System.Array.Copy(tk, segKind, keep);
            System.Array.Copy(tw, segWheel, keep);
            Count = keep;
            head = keep % cap;
            UploadAll();
        }
        Capacity = cap;
        if (head >= Capacity) head = 0;
        ApplyDrawCount();
    }

    int Slot(int chronological)
    {
        // Chronological 0 = oldest live segment.
        int start = (head - Count + Capacity * 2) % Capacity;
        return (start + chronological) % Capacity;
    }

    void ApplyDrawCount()
    {
        if (mesh == null) return;
        // Draw only the live prefix of the index buffer. When the ring
        // is full that is the whole capacity; while filling, segments
        // occupy slots [0, Count) so the prefix is exact. Capacity
        // changes compact the ring to restore that layout.
        mesh.subMeshCount = 1;
        mesh.SetSubMesh(0, new UnityEngine.Rendering.SubMeshDescriptor(0, Count * 6),
                        UnityEngine.Rendering.MeshUpdateFlags.DontRecalculateBounds);
        mesh.bounds = new Bounds(Vector3.zero, new Vector3(4000f, 400f, 4000f));
        if (rend != null) rend.enabled = Count > 0;
    }

    // Bench diagnostic: force a full vertex-buffer re-upload.
    public void ForceUpload() { UploadAll(); }

    void UploadAll()
    {
        mesh.SetVertexBufferData(vtx, 0, 0, vtx.Length);
        mesh.bounds = new Bounds(Vector3.zero, new Vector3(4000f, 400f, 4000f));
    }

    // One ribbon quad between cross section A (aL/aR) and B (bL/bR).
    // vA/vB are arc-length metres for the tread striping in the shader.
    public void EmitQuad(Vector3 aL, Vector3 aR, Vector3 bL, Vector3 bR,
                         float alphaA, float alphaB, float vA, float vB,
                         string wheel = null, int kind = KindRibbon)
    {
        int s = head;
        segKind[s] = kind; segWheel[s] = wheel;
        head = (head + 1) % Capacity;
        if (Count < Capacity) Count++;
        int o = s * 4;
        vertAlpha[o] = vertAlpha[o + 1] = Mathf.Clamp01(alphaA);
        vertAlpha[o + 2] = vertAlpha[o + 3] = Mathf.Clamp01(alphaB);
        vtx[o]     = new Vtx { pos = aL, uv = new Vector2(0f, vA) };
        vtx[o + 1] = new Vtx { pos = aR, uv = new Vector2(1f, vA) };
        vtx[o + 2] = new Vtx { pos = bL, uv = new Vector2(0f, vB) };
        vtx[o + 3] = new Vtx { pos = bR, uv = new Vector2(1f, vB) };
        for (int i = 0; i < 4; i++)
            vtx[o + i].col = new Color32(12, 12, 14, (byte)(vertAlpha[o + i] * 255f));
        birth[s] = Time.time;
        TotalEmitted++;
        // Partial upload of just this quad (4 verts), not the pool.
        mesh.SetVertexBufferData(vtx, o, o, 4);
        ApplyDrawCount();
    }

    public void Clear()
    {
        Count = 0; head = 0;
        ApplyDrawCount();
    }

    // Fade-out sweep, throttled: only segments inside the fade window
    // get their colour rewritten, and the colour buffer is re-uploaded
    // only when something actually changed.
    void Update()
    {
        if (Count == 0 || Time.time < fadeCheckT) return;
        fadeCheckT = Time.time + 0.2f;
        bool changed = false;
        bool anyVisible = false;
        for (int i = 0; i < Count; i++)
        {
            int s = Slot(i);
            float age = Time.time - birth[s];
            if (age < LifeSeconds) { anyVisible = true; continue; }
            float k = FadeSeconds > 0.01f
                ? Mathf.Clamp01(1f - (age - LifeSeconds) / FadeSeconds) : 0f;
            if (k > 0.004f) anyVisible = true;
            int o = s * 4;
            for (int j = 0; j < 4; j++)
            {
                byte a = (byte)(vertAlpha[o + j] * k * 255f);
                if (vtx[o + j].col.a != a) { vtx[o + j].col.a = a; changed = true; }
            }
        }
        if (!anyVisible)
        {
            // P5b: every segment has faded out -- recycle the pool
            // and switch the renderer off instead of paying one
            // transparent draw call forever after the first mark.
            // Clear() resets head/Count; the next EmitQuad turns
            // the renderer back on via ApplyDrawCount.
            Clear();
            return;
        }
        if (changed) UploadAll();
    }

    // ---- bench / diagnostics ----
    public int ActiveAlphaCount(float minAlpha = 0.02f)
    {
        int n = 0;
        for (int i = 0; i < Count; i++)
        {
            int o = Slot(i) * 4;
            if (vtx[o].col.a > minAlpha * 255f || vtx[o + 2].col.a > minAlpha * 255f) n++;
        }
        return n;
    }

    public float MaxAlpha()
    {
        float m = 0f;
        for (int i = 0; i < Count; i++)
        {
            int o = Slot(i) * 4;
            m = Mathf.Max(m, vertAlpha[o], vertAlpha[o + 2]);
        }
        return m;
    }

    // Chronological segment i: centre, width (mean of both cross
    // sections), alpha, and the y span of its four corners.
    public bool SegmentInfo(int i, out Vector3 centre, out float width,
                            out float alpha, out float yMin, out float yMax)
    {
        centre = Vector3.zero; width = 0f; alpha = 0f; yMin = 0f; yMax = 0f;
        if (i < 0 || i >= Count) return false;
        int o = Slot(i) * 4;
        centre = (vtx[o].pos + vtx[o + 1].pos + vtx[o + 2].pos + vtx[o + 3].pos) * 0.25f;
        width = (Vector3.Distance(vtx[o].pos, vtx[o + 1].pos)
               + Vector3.Distance(vtx[o + 2].pos, vtx[o + 3].pos)) * 0.5f;
        alpha = Mathf.Max(vertAlpha[o], vertAlpha[o + 2]);
        yMin = Mathf.Min(Mathf.Min(vtx[o].pos.y, vtx[o + 1].pos.y), Mathf.Min(vtx[o + 2].pos.y, vtx[o + 3].pos.y));
        yMax = Mathf.Max(Mathf.Max(vtx[o].pos.y, vtx[o + 1].pos.y), Mathf.Max(vtx[o + 2].pos.y, vtx[o + 3].pos.y));
        return true;
    }

    // Chronological segment i split by cross section (bench P5b:
    // launch continuity gaps + alpha feather profile).
    public bool SegmentDetail(int i, out Vector3 aCentre, out Vector3 bCentre,
                              out float alphaA, out float alphaB)
    {
        aCentre = Vector3.zero; bCentre = Vector3.zero; alphaA = 0f; alphaB = 0f;
        if (i < 0 || i >= Count) return false;
        int o = Slot(i) * 4;
        aCentre = (vtx[o].pos + vtx[o + 1].pos) * 0.5f;
        bCentre = (vtx[o + 2].pos + vtx[o + 3].pos) * 0.5f;
        alphaA = vertAlpha[o]; alphaB = vertAlpha[o + 2];
        return true;
    }

    // Chronological segment i metadata: emitting wheel key (e.g.
    // Wheel_RL; null for bench/component quads) and Kind* tag.
    public bool SegmentMeta(int i, out int kind, out string wheel)
    {
        kind = KindRibbon; wheel = null;
        if (i < 0 || i >= Count) return false;
        int s = Slot(i);
        kind = segKind[s]; wheel = segWheel[s];
        return true;
    }

    // Bench: actual vertex-colour alpha bytes + segment age, to
    // distinguish CPU vertAlpha from what the GPU buffer holds
    // after the fade sweep (slope invisible-marks hunt).
    public bool SegmentColour(int i, out int colA0, out int colA1, out float age)
    {
        colA0 = 0; colA1 = 0; age = -1f;
        if (i < 0 || i >= Count) return false;
        int s = Slot(i); int o = s * 4;
        colA0 = vtx[o].col.a; colA1 = vtx[o + 2].col.a;
        age = Time.time - birth[s];
        return true;
    }

    public bool SegmentCorners(int i, out Vector3 aL, out Vector3 aR,
                               out Vector3 bL, out Vector3 bR)
    {
        aL = aR = bL = bR = Vector3.zero;
        if (i < 0 || i >= Count) return false;
        int o = Slot(i) * 4;
        aL = vtx[o].pos; aR = vtx[o + 1].pos;
        bL = vtx[o + 2].pos; bR = vtx[o + 3].pos;
        return true;
    }

    public Bounds LiveBounds()
    {
        var b = new Bounds(Vector3.zero, Vector3.zero);
        bool first = true;
        for (int i = 0; i < Count; i++)
        {
            int o = Slot(i) * 4;
            for (int j = 0; j < 4; j++)
            {
                if (first) { b = new Bounds(vtx[o + j].pos, Vector3.zero); first = false; }
                else b.Encapsulate(vtx[o + j].pos);
            }
        }
        return b;
    }
}
