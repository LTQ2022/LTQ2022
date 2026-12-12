using UnityEngine;

// Stage-2 parked aircraft / military vehicles (web-build GLBs converted
// to FBX in Resources/Stage2 by worker C). Models are normalised at
// runtime to real lengths; colliders are a few visible-body boxes
// (fuselage/hull), wings register as overhead, never a full invisible
// bounding box under a wing.
public partial class NewCityBuilder
{
    // Yaw offsets (deg) correcting each converted model's nose axis;
    // set from worker C's orientation report.
    const float AirlinerNoseYaw = 0f;
    const float FighterNoseYaw = 0f;
    const float MilTruckNoseYaw = 0f;
    const float TankNoseYaw = 0f;
    const float IfvNoseYaw = 0f;

    static GameObject PlaceStage2Model(Ctx ctx, string res, string name,
        Vector3 pos, float yawDeg, float targetLen, Color tintIfNoTex)
    {
        var prefab = Resources.Load<GameObject>("Stage2/" + res);
        if (prefab == null)
        {
            Debug.LogWarning("STAGE2_MODEL missing Resources/Stage2/" + res);
            return null;
        }
        ctx.chunk = "stage2vehicles";
        var go = Object.Instantiate(prefab);
        go.name = name;
        go.transform.SetParent(ctx.ChunkRoot().transform, false);
        // Measure raw bounds, normalise length, ground at y=0, centre XZ.
        Bounds Raw()
        {
            // Manual world bounds from mesh localBounds: renderer.bounds
            // is stale in the same frame as a scale/rotation change.
            var b = new Bounds(go.transform.position, Vector3.zero);
            bool first = true;
            foreach (var mf in go.GetComponentsInChildren<MeshFilter>())
            {
                if (mf.sharedMesh == null) continue;
                var lb = mf.sharedMesh.bounds;
                var m = mf.transform.localToWorldMatrix;
                for (int i = 0; i < 8; i++)
                {
                    var c = new Vector3(
                        (i & 1) == 0 ? lb.min.x : lb.max.x,
                        (i & 2) == 0 ? lb.min.y : lb.max.y,
                        (i & 4) == 0 ? lb.min.z : lb.max.z);
                    var w = m.MultiplyPoint3x4(c);
                    if (first) { b = new Bounds(w, Vector3.zero); first = false; }
                    else b.Encapsulate(w);
                }
            }
            return b;
        }
        var b0 = Raw();
        float len = Mathf.Max(b0.size.x, Mathf.Max(b0.size.y, b0.size.z));
        float s = targetLen / Mathf.Max(0.01f, len);
        go.transform.localScale = go.transform.localScale * s; // FBX root carries unit scale
        // Converted FBX: nose -Y, dorsal +Z (verified in bench frames).
        // Pitch -90 about X stands it up nose +Z, dorsal +Y, then yaw.
        go.transform.rotation = Quaternion.AngleAxis(yawDeg, Vector3.up)
            * Quaternion.AngleAxis(-90f, Vector3.right);
        go.transform.position = pos;
        var b1 = Raw();
        go.transform.position += new Vector3(pos.x - b1.center.x, -b1.min.y, pos.z - b1.center.z);
        // Tint materials whose textures did not survive conversion
        // (KTX2 in source GLBs is unreadable by Unity, Apache precedent).
        int tinted = 0;
        string texName = res == "miltruck" ? "skin_color_lod1"
            : res == "tank" ? "body_color" : res == "ifv" ? "low_color" : "skin_color";
        var skin = Resources.Load<Texture2D>("Stage2/tex_" + res + "/" + texName);
        foreach (var r in go.GetComponentsInChildren<Renderer>())
        {
            var ms = r.materials;
            for (int i = 0; i < ms.Length; i++)
                if (ms[i] != null && ms[i].mainTexture == null && skin != null
                    && ms[i].color.grayscale > 0.28f)
                { ms[i].mainTexture = skin; if (ms[i].color.grayscale > 0.5f) ms[i].color = Color.white; tinted++; }
            r.materials = ms;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
            r.receiveShadows = true;
        }
        // Distance culling for parked models (tank 63k tris etc.):
        // culled when below ~1.5% of screen height (fog covers pop).
        var lod = go.AddComponent<LODGroup>();
        lod.SetLODs(new[] { new LOD(0.015f, go.GetComponentsInChildren<Renderer>()) });
        lod.RecalculateBounds();
        var b2 = Raw();
        Debug.Log($"STAGE2_MODEL {name} size=({b2.size.x:F1},{b2.size.y:F1},{b2.size.z:F1}) tinted={tinted}");
        return go;
    }

    // Fictional teal/gold livery (no real airline marks): recolour the
    // model's own stripe/belly materials and rudder, then lay inset
    // fin panels + a rear-fuselage swoosh as merged quads hugging the
    // airframe (fin top y=11.7, panels inset ~0.5m from the outline).
    static void ApplyAirlinerLivery(Ctx ctx, GameObject go, float x, float z, string tag)
    {
        var teal = new Color(0.04f, 0.38f, 0.46f);
        foreach (var r in go.GetComponentsInChildren<Renderer>())
        {
            var ms = r.materials;
            bool dirty = false;
            for (int i = 0; i < ms.Length; i++)
            {
                if (ms[i] == null) continue;
                if (ms[i].name.Contains("paint_stripe"))
                { ms[i].color = teal; ms[i].mainTexture = null; dirty = true; }
                else if (ms[i].name.Contains("paint_belly"))
                { ms[i].color = new Color(0.60f, 0.65f, 0.70f); dirty = true; }
            }
            if (dirty) r.materials = ms;
        }
        foreach (var mf in go.GetComponentsInChildren<MeshFilter>())
        {
            if (!mf.name.Contains("rudder") || mf.name.Contains("wicks")) continue;
            var r = mf.GetComponent<Renderer>();
            if (r == null) continue;
            var ms = r.materials;
            for (int i = 0; i < ms.Length; i++)
                if (ms[i] != null && !ms[i].name.Contains("panel_gap"))
                { ms[i].color = teal; ms[i].mainTexture = null; }
            r.materials = ms;
        }
        // fin panels, diagonal gold band, white diamond (both sides)
        var fin = ctx.B("pavilionRoof");
        var gold = ctx.B("yellow");
        var white = ctx.B("white");
        Vector3 P(float dx, float y, float zo) => new Vector3(x + dx, y, z + zo);
        foreach (float s in new[] { 1f, -1f })
        {
            float zo = 0.17f * s;
            var lr = P(-11.5f, 6.0f, zo); var lt = P(-14.8f, 11.15f, zo);
            var tt = P(-17.0f, 11.15f, zo); var tr = P(-17.8f, 6.0f, zo);
            if (s > 0) fin.Quad(tr, lr, lt, tt, Vector2.zero, Vector2.right, Vector2.one, Vector2.up);
            else fin.Quad(lr, tr, tt, lt, Vector2.zero, Vector2.right, Vector2.one, Vector2.up);
            var g1 = P(-14.35f, 10.3f, zo * 1.12f); var g2 = P(-17.45f, 7.3f, zo * 1.12f);
            var g3 = P(-17.55f, 6.45f, zo * 1.12f); var g4 = P(-15.0f, 9.55f, zo * 1.12f);
            if (s > 0) gold.Quad(g3, g4, g1, g2, Vector2.zero, Vector2.right, Vector2.one, Vector2.up);
            else gold.Quad(g4, g3, g2, g1, Vector2.zero, Vector2.right, Vector2.one, Vector2.up);
            float zd = 0.20f * s;
            var dT = P(-15.9f, 10.15f, zd); var dR = P(-15.05f, 9.3f, zd);
            var dB = P(-15.9f, 8.45f, zd); var dL = P(-16.75f, 9.3f, zd);
            if (s > 0) white.Quad(dB, dR, dT, dL, Vector2.zero, Vector2.right, Vector2.one, Vector2.up);
            else white.Quad(dR, dB, dL, dT, Vector2.zero, Vector2.right, Vector2.one, Vector2.up);
            // rear-fuselage swoosh sweeping from the fin root forward
            var s1 = P(-17.5f, 6.2f, 1.02f * s); var s2 = P(-11f, 4.95f, 1.88f * s);
            var s3 = P(-4f, 4.6f, 1.93f * s); var s4 = P(-4f, 4.18f, 1.97f * s);
            var s5 = P(-11f, 4.38f, 1.94f * s); var s6 = P(-16.8f, 5.25f, 1.18f * s);
            if (s > 0)
            {
                fin.Quad(s6, s5, s2, s1, Vector2.zero, Vector2.right, Vector2.one, Vector2.up);
                fin.Quad(s5, s4, s3, s2, Vector2.zero, Vector2.right, Vector2.one, Vector2.up);
            }
            else
            {
                fin.Quad(s5, s6, s1, s2, Vector2.zero, Vector2.right, Vector2.one, Vector2.up);
                fin.Quad(s4, s5, s2, s3, Vector2.zero, Vector2.right, Vector2.one, Vector2.up);
            }
        }
        ctx.AddOverhead("airliner_livery_" + tag, new Vector3(x - 10.5f, 7.4f, z),
                        new Vector3(15f, 9.4f, 4.2f));
        // teal intake bands on both nacelles (inside engine colliders)
        foreach (float ez in new[] { z - 5.5f, z + 5.5f })
            ctx.Tube(new Vector3(x + 5.95f, 1.6f, ez), new Vector3(x + 6.42f, 1.6f, ez),
                     1.34f, 1.34f, "pavilionRoof", 14);
    }

    static void BuildStage2Vehicles(Ctx ctx)
    {
        // 2 airliners on apron, nose east, parked z=-248 (stage-4: moved
        // 14m north so the terminal jet bridges dock at the L1 doors;
        // wingtips z[-265.6,-230.4] stay clear of the equipment road
        // north line z=-228 and the taxi-lane edge z=-278). Fuselage
        // collider only (wings overhead), engines as small boxes.
        foreach (var (x, z, tag) in new[] { (1020f, -248f, "a"), (1330f, -248f, "b") })
        {
            var go = PlaceStage2Model(ctx, "airliner", "airliner_" + tag,
                new Vector3(x, 0, z), AirlinerNoseYaw + 90f, 38f, new Color(0.82f, 0.84f, 0.86f));
            if (go == null) continue;
            ctx.chunk = "stage2vehicles";
            ctx.AddBoxCollider("airliner_fuselage_" + tag, "prop",
                new Vector3(x, 3.7f, z), new Vector3(34f, 3.6f, 4.2f));
            ctx.AddBoxCollider("airliner_engine_l_" + tag, "prop",
                new Vector3(x + 4.05f, 1.6f, z - 5.5f), new Vector3(4.9f, 2.6f, 2.6f));
            ctx.AddBoxCollider("airliner_engine_r_" + tag, "prop",
                new Vector3(x + 4.05f, 1.6f, z + 5.5f), new Vector3(4.9f, 2.6f, 2.6f));
            ctx.AddOverhead("airliner_wing_" + tag, new Vector3(x, 4.4f, z),
                new Vector3(7f, 0.6f, 35f));
            ctx.AoDisc(x, z, 17f);
            ApplyAirlinerLivery(ctx, go, x, z, tag);
        }
        // 2 fighters on fighter apron, nose east toward east gate.
        foreach (var (x, z, tag) in new[] { (1520f, 610f, "a"), (1520f, 710f, "b") })
        {
            var go = PlaceStage2Model(ctx, "fighter", "fighter_" + tag,
                new Vector3(x, 0, z), FighterNoseYaw + 90f, 16.2f, new Color(0.55f, 0.58f, 0.62f));
            if (go == null) continue;
            ctx.chunk = "stage2vehicles";
            ctx.AddBoxCollider("fighter_body_" + tag, "prop",
                new Vector3(x, 1.7f, z), new Vector3(15f, 3.2f, 3.4f));
            ctx.AddBoxCollider("fighter_wing_" + tag, "prop",
                new Vector3(x - 2.5f, 1.35f, z), new Vector3(6.5f, 1.1f, 10.1f));
            ctx.AoDisc(x, z, 8f);
        }
        // C-130-like transport (the "miltruck" GLB is actually a
        // 4-prop transport aircraft) on the fighter apron SW corner.
        var c130 = PlaceStage2Model(ctx, "miltruck", "transport_c130",
            new Vector3(1460f, 0, 568f), MilTruckNoseYaw + 90f, 38f, new Color(0.42f, 0.46f, 0.40f));
        if (c130 != null)
        {
            ctx.chunk = "stage2vehicles";
            ctx.AddBoxCollider("transport_fuselage", "prop", new Vector3(1460f, 3.6f, 568f), new Vector3(28f, 3.8f, 4.5f));
            ctx.AddOverhead("transport_wing", new Vector3(1460f, 6.5f, 568f), new Vector3(8f, 0.6f, 38f));
            ctx.AoDisc(1460f, 568f, 15f);
        }
        // Procedural military trucks (no truck GLB in web assets):
        // cab + canvas cargo bed + 6 wheels, west-row bays nose east.
        ctx.chunk = "stage2vehicles";
        foreach (float tz in new[] { 96f, 132f, 168f, 204f })
        {
            float tx = 770f;
            ctx.Box("miltruck_cab", "prop", new Vector3(tx + 2.6f, 1.55f, tz), new Vector3(2.2f, 2.3f, 2.5f), "olive", "olive", 0.2f, 0.2f);
            ctx.Box("miltruck_bed", "prop", new Vector3(tx - 1.2f, 1.15f, tz), new Vector3(5.2f, 1.1f, 2.5f), "olive", "olive", 0.2f, 0.2f);
            ctx.Box("miltruck_canvas", "prop", new Vector3(tx - 1.2f, 2.45f, tz), new Vector3(5.0f, 1.5f, 2.4f), "camo", "camo", 0.15f, 0.15f);
            ctx.Box("miltruck_glass", "sign", new Vector3(tx + 3.72f, 2.05f, tz), new Vector3(0.06f, 0.9f, 2.2f), "terminalGlass", "terminalGlass", 0.3f, 0.3f, collider: false);
            // stage-4 truck detail: grille, headlights, mirrors, bumper,
            // fuel tank, mudflaps, canvas tie-down ribs (all inside the
            // cab/bed collider footprints or flush on their faces)
            ctx.Box("miltruck_grille", "sign", new Vector3(tx + 3.72f, 1.05f, tz), new Vector3(0.06f, 0.85f, 1.7f), "darkMetal", "darkMetal", 0.3f, 0.3f, collider: false);
            foreach (float hz in new[] { tz - 0.95f, tz + 0.95f })
                ctx.Box("miltruck_headlight", "sign", new Vector3(tx + 3.73f, 1.32f, hz), new Vector3(0.07f, 0.34f, 0.42f), "lampHead", "lampHead", 0.4f, 0.4f, collider: false);
            ctx.Box("miltruck_bumper", "prop", new Vector3(tx + 3.85f, 0.5f, tz), new Vector3(0.22f, 0.42f, 2.5f), "darkMetal", "darkMetal", 0.25f, 0.25f);
            foreach (float mz in new[] { tz - 1.42f, tz + 1.42f })
            {
                ctx.Tube(new Vector3(tx + 3.55f, 2.35f, tz + (mz > tz ? 1.2f : -1.2f)),
                         new Vector3(tx + 3.55f, 2.35f, mz), 0.035f, 0.035f, "darkMetal", 4);
                ctx.Box("miltruck_mirror", "prop", new Vector3(tx + 3.55f, 2.2f, mz), new Vector3(0.08f, 0.5f, 0.3f), "darkMetal", "darkMetal", 0.3f, 0.3f);
            }
            ctx.Tube(new Vector3(tx + 0.6f, 0.62f, tz - 1.18f), new Vector3(tx + 2.2f, 0.62f, tz - 1.18f), 0.34f, 0.34f, "pole", 10);
            ctx.Tube(new Vector3(tx + 0.6f, 0.62f, tz + 1.18f), new Vector3(tx + 2.2f, 0.62f, tz + 1.18f), 0.34f, 0.34f, "pole", 10);
            foreach (float fx in new[] { tx - 3.85f, tx - 2.45f })
                foreach (float fz in new[] { tz - 1.25f, tz + 1.25f })
                    ctx.Box("miltruck_mudflap", "prop", new Vector3(fx, 0.42f, fz), new Vector3(0.08f, 0.75f, 0.5f), "tyre", "tyre", 0.3f, 0.3f, collider: false);
            for (int i = 0; i < 5; i++) // canvas ribs
                ctx.Box("miltruck_canvas_rib", "prop", new Vector3(tx - 3.3f + i * 1.05f, 2.45f, tz),
                        new Vector3(0.14f, 1.54f, 2.44f), "olive", "olive", 0.2f, 0.2f, collider: false);
            foreach (float lz in new[] { tz - 1.0f, tz + 1.0f }) // tail lights
                ctx.Box("miltruck_taillight", "sign", new Vector3(tx - 3.82f, 1.05f, lz), new Vector3(0.07f, 0.3f, 0.4f), "tlRed", "tlRed", 0.4f, 0.4f, collider: false);
            foreach (float wx in new[] { tx + 2.7f, tx - 1.8f, tx - 3.2f })
                foreach (float wz in new[] { tz - 1.25f, tz + 1.25f })
                {
                    ctx.Box("miltruck_wheel", "prop", new Vector3(wx, 0.52f, wz),
                        new Vector3(1.04f, 1.04f, 0.36f), "tyre", "tyre", 0.3f, 0.3f, collider: false);
                    ctx.Box("miltruck_hub", "prop", new Vector3(wx, 0.52f, wz),
                        new Vector3(0.42f, 0.42f, 0.4f), "stone", "stone", 0.3f, 0.3f, collider: false);
                }
            ctx.AoDisc(tx, tz, 4.6f);
        }
        var tank = PlaceStage2Model(ctx, "tank", "tank_0",
            new Vector3(985f, 0, 98f), TankNoseYaw + 90f, 9.7f, new Color(0.36f, 0.40f, 0.28f));
        if (tank != null)
        {
            ctx.chunk = "stage2vehicles";
            ctx.AddBoxCollider("tank_body", "prop", new Vector3(985f, 1.4f, 98f), new Vector3(8f, 2.8f, 3.8f));
            ctx.AoDisc(985f, 98f, 5f);
        }
        var ifv = PlaceStage2Model(ctx, "ifv", "ifv_0",
            new Vector3(1035f, 0, 98f), IfvNoseYaw + 90f, 7.7f, new Color(0.36f, 0.40f, 0.28f));
        if (ifv != null)
        {
            ctx.chunk = "stage2vehicles";
            ctx.AddBoxCollider("ifv_body", "prop", new Vector3(1035f, 1.4f, 98f), new Vector3(7.7f, 2.8f, 3.8f));
            ctx.AoDisc(1035f, 98f, 4.5f);
        }
    }
}
