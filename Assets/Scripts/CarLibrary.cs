using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;

// =====================================================================
// 车库 / car library (ai2-traffic, 2026-12-15).
// Real production cars from free Sketchfab models (CC BY / Free Standard,
// credits in Resources/Traffic/ATTRIBUTION.txt), converted offline by
// Tools/traffic/prep_cars.py into Resources/Traffic/Cars/<id>.bytes +
// Standard-shader material assets. No glTF package, no Blender.
//
// CarLibrary.Build(id, paint) returns a ready GameObject:
//   <root "Car_<id>">            origin on the ground, nose +Z, real size
//     visual
//       Body                    mesh with every non-wheel part
//       Wheel_FL/FR/RL/RR       pivot at the wheel centre (spin about local X,
//                               steer about local Y) -- same names the player
//                               cars use, so Vehicle.RegisterWheels finds them
// Meshes are shared between instances (one upload per model); paint is a
// material instance per (material, colour), shared too.
// =====================================================================
public static class CarLibrary
{
    public enum Kind { Car, Luxury, Police, Swat }

    public class Spec
    {
        public string id, name;          // name: Chinese display name
        public Kind kind;
        public float weight = 1f;        // traffic mix weight
        public float massKg = 1600f;
        public float powerKw = 150f;     // real rated power
        public float topKmh = 200f;      // real top speed
        public float zeroTo100 = 8f;     // real 0-100 km/h, s
        public bool paintable = true;
        public bool garage;              // shows in the 车库 page (drivable)
    }

    public class Model
    {
        public Spec spec;
        public float length, width, height, wheelR, wheelbase;
        public Material[] mats;
        public byte[] matCat;            // 0 generic, 1 paint, 2 glass, 3 light, 4 tyre
        public byte[] matZone;           // lamps: 0 none, 1 head, 2 tail/brake, 3 indicator, 4 reverse
        public sbyte[] matSide;          // lamps: -1 left, +1 right (car's own x)
        public readonly List<Part> parts = new List<Part>();
    }

    public class Part { public string name; public Vector3 pivot; public Mesh mesh; public int[] matIndex; }

    static readonly Dictionary<string, Spec> specs = new Dictionary<string, Spec>();
    static readonly List<Spec> order = new List<Spec>();
    static readonly Dictionary<string, Model> models = new Dictionary<string, Model>();
    static readonly Dictionary<long, Material> paintCache = new Dictionary<long, Material>();
    static bool loaded;

    // real-world new-car colour mix (white leads in China, then black, grey, silver, blue, red)
    public static readonly Color[] StreetPalette = {
        new Color(0.93f,0.93f,0.92f), new Color(0.93f,0.93f,0.92f), new Color(0.90f,0.90f,0.88f), new Color(0.95f,0.95f,0.95f),
        new Color(0.04f,0.04f,0.05f), new Color(0.04f,0.04f,0.05f), new Color(0.06f,0.06f,0.07f),
        new Color(0.33f,0.34f,0.36f), new Color(0.24f,0.25f,0.27f),
        new Color(0.63f,0.64f,0.66f), new Color(0.70f,0.71f,0.72f),
        new Color(0.07f,0.15f,0.35f), new Color(0.15f,0.28f,0.50f),
        new Color(0.48f,0.05f,0.06f), new Color(0.32f,0.28f,0.22f), new Color(0.20f,0.30f,0.24f),
    };

    // supercar paint (what these are really ordered in)
    public static readonly Color[] LuxuryPalette = {
        new Color(0.93f,0.93f,0.92f), new Color(0.03f,0.03f,0.04f), new Color(0.55f,0.03f,0.03f), new Color(0.80f,0.07f,0.04f),
        new Color(0.98f,0.62f,0.05f), new Color(0.95f,0.80f,0.08f), new Color(0.32f,0.55f,0.12f), new Color(0.05f,0.18f,0.55f),
        new Color(0.25f,0.26f,0.28f), new Color(0.62f,0.63f,0.66f), new Color(0.04f,0.20f,0.14f), new Color(0.35f,0.10f,0.45f),
    };

    public static IList<Spec> All { get { EnsureLoaded(); return order; } }

    public static Spec GetSpec(string id) { EnsureLoaded(); Spec s; specs.TryGetValue(id, out s); return s; }

    static void EnsureLoaded()
    {
        if (loaded) return;
        loaded = true;
        var ta = Resources.Load<TextAsset>("Traffic/catalog");
        if (ta == null) { Debug.LogWarning("CARLIB no Resources/Traffic/catalog.txt"); return; }
        foreach (var raw in ta.text.Split('\n'))
        {
            var l = raw.Trim();
            if (l.Length == 0 || l[0] == '#') continue;
            // id kind weight mass_kg power_kw top_kmh 0-100_s paintable garage name...
            var p = l.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 10) continue;
            var s = new Spec();
            s.id = p[0];
            s.kind = p[1] == "luxury" ? Kind.Luxury : p[1] == "police" ? Kind.Police : p[1] == "swat" ? Kind.Swat : Kind.Car;
            s.weight = F(p[2]); s.massKg = F(p[3]); s.powerKw = F(p[4]); s.topKmh = F(p[5]); s.zeroTo100 = F(p[6]);
            s.paintable = p[7] == "1"; s.garage = p[8] == "1";
            s.name = string.Join(" ", p, 9, p.Length - 9);
            if (Resources.Load<TextAsset>("Traffic/Cars/" + s.id) == null) { Debug.LogWarning("CARLIB missing mesh for " + s.id); continue; }
            specs[s.id] = s; order.Add(s);
        }
        Debug.Log("CARLIB catalog cars=" + order.Count);
    }

    static float F(string s) { return float.Parse(s, CultureInfo.InvariantCulture); }

    public static Model GetModel(string id)
    {
        EnsureLoaded();
        Model m;
        if (models.TryGetValue(id, out m)) return m;
        var spec = GetSpec(id);
        if (spec == null) return null;
        var ta = Resources.Load<TextAsset>("Traffic/Cars/" + id);
        if (ta == null) return null;
        try { m = Parse(ta.bytes); }
        catch (Exception e) { Debug.LogError("CARLIB parse " + id + ": " + e.Message); return null; }
        m.spec = spec;
        models[id] = m;
        Resources.UnloadAsset(ta);
        return m;
    }

    static Model Parse(byte[] data)
    {
        var m = new Model();
        using (var br = new BinaryReader(new MemoryStream(data)))
        {
            if (new string(br.ReadChars(4)) != "TCAR") throw new Exception("bad magic");
            if (br.ReadInt32() != 3) throw new Exception("old car format");
            m.length = br.ReadSingle(); m.width = br.ReadSingle(); m.height = br.ReadSingle();
            m.wheelR = br.ReadSingle(); m.wheelbase = br.ReadSingle();
            int nm = br.ReadInt32();
            m.mats = new Material[nm]; m.matCat = new byte[nm]; m.matZone = new byte[nm]; m.matSide = new sbyte[nm];
            for (int i = 0; i < nm; i++)
            {
                string name = Str(br); m.matCat[i] = br.ReadByte(); Str(br);
                m.matZone[i] = br.ReadByte(); m.matSide[i] = br.ReadSByte();
                m.mats[i] = Resources.Load<Material>("Traffic/Mats/" + name);
                if (m.mats[i] == null) { m.mats[i] = Fallback(); Debug.LogWarning("CARLIB missing material " + name); }
            }
            int np = br.ReadInt32();
            for (int p = 0; p < np; p++)
            {
                var part = new Part();
                part.name = Str(br);
                part.pivot = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                var lo = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                var ext = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                int ns = br.ReadInt32();
                var pos = new List<Vector3>(); var nrm = new List<Vector3>(); var uv = new List<Vector2>();
                var tris = new List<int[]>(); var mi = new int[ns];
                for (int s = 0; s < ns; s++)
                {
                    mi[s] = br.ReadInt32();
                    int nv = br.ReadInt32();
                    int b = pos.Count;
                    var qb = br.ReadBytes(nv * 6);
                    for (int i = 0; i < nv; i++)
                    {
                        float qx = (BitConverter.ToInt16(qb, i * 6) + 32768f) / 65535f;
                        float qy = (BitConverter.ToInt16(qb, i * 6 + 2) + 32768f) / 65535f;
                        float qz = (BitConverter.ToInt16(qb, i * 6 + 4) + 32768f) / 65535f;
                        pos.Add(new Vector3(lo.x + qx * ext.x, lo.y + qy * ext.y, lo.z + qz * ext.z));
                    }
                    var nb = br.ReadBytes(nv * 3);
                    for (int i = 0; i < nv; i++)
                        nrm.Add(new Vector3((sbyte)nb[i * 3], (sbyte)nb[i * 3 + 1], (sbyte)nb[i * 3 + 2]).normalized);
                    var ub = br.ReadBytes(nv * 4);
                    for (int i = 0; i < nv; i++)
                        uv.Add(new Vector2(Mathf.HalfToFloat(BitConverter.ToUInt16(ub, i * 4)), Mathf.HalfToFloat(BitConverter.ToUInt16(ub, i * 4 + 2))));
                    int ni = br.ReadInt32();
                    bool wide = br.ReadByte() != 0;
                    var idx = new int[ni];
                    if (wide)
                    {
                        var bi = br.ReadBytes(ni * 4);
                        for (int i = 0; i < ni; i++) idx[i] = (int)BitConverter.ToUInt32(bi, i * 4) + b;
                    }
                    else
                    {
                        var bi = br.ReadBytes(ni * 2);
                        for (int i = 0; i < ni; i++) idx[i] = BitConverter.ToUInt16(bi, i * 2) + b;
                    }
                    tris.Add(idx);
                }
                var mesh = new Mesh { name = part.name };
                if (pos.Count > 65000) mesh.indexFormat = IndexFormat.UInt32;
                mesh.SetVertices(pos); mesh.SetNormals(nrm); mesh.SetUVs(0, uv);
                mesh.subMeshCount = ns;
                for (int s = 0; s < ns; s++) mesh.SetTriangles(tris[s], s, false);
                mesh.RecalculateBounds();
                bool needTangents = false;
                foreach (var k in mi) if (m.mats[k] != null && m.mats[k].IsKeywordEnabled("_NORMALMAP")) needTangents = true;
                if (needTangents) mesh.RecalculateTangents();
                part.mesh = mesh; part.matIndex = mi;
                m.parts.Add(part);
            }
        }
        return m;
    }

    static string Str(BinaryReader br)
    {
        int n = br.ReadUInt16();
        return System.Text.Encoding.UTF8.GetString(br.ReadBytes(n));
    }

    static float[] ReadFloats(BinaryReader br, int n)
    {
        var b = br.ReadBytes(n * 4);
        var f = new float[n];
        Buffer.BlockCopy(b, 0, f, 0, b.Length);
        return f;
    }

    static Material fallbackMat;
    static Material Fallback()
    {
        if (fallbackMat == null) fallbackMat = new Material(Shader.Find("Standard")) { color = Color.gray };
        return fallbackMat;
    }

    // ---------------------------------------------------------------- build
    public static GameObject Build(string id, Color? paint)
    {
        var m = GetModel(id);
        if (m == null) return null;
        var root = new GameObject("Car_" + id);
        var info = root.AddComponent<CarInfo>();
        info.id = id; info.model = m;
        var visual = new GameObject("visual");
        visual.transform.SetParent(root.transform, false);
        foreach (var p in m.parts)
        {
            var go = new GameObject(p.name);
            go.transform.SetParent(visual.transform, false);
            go.transform.localPosition = p.pivot;
            Transform meshHolder = go.transform;
            if (p.name != "Body")
            {
                // child holds the mesh so the pivot can spin/steer without moving it
                var mh = new GameObject(p.name + "_mesh");
                mh.transform.SetParent(go.transform, false);
                meshHolder = mh.transform;
            }
            var mf = meshHolder.gameObject.AddComponent<MeshFilter>();
            mf.sharedMesh = p.mesh;
            var mr = meshHolder.gameObject.AddComponent<MeshRenderer>();
            var mats = new Material[p.matIndex.Length];
            for (int i = 0; i < mats.Length; i++) mats[i] = m.mats[p.matIndex[i]];
            mr.sharedMaterials = mats;
            for (int i = 0; i < mats.Length; i++)
                if (m.matZone[p.matIndex[i]] != 0) info.lampSlots.Add(new CarInfo.LampSlot { r = mr, slot = i, zone = m.matZone[p.matIndex[i]], side = m.matSide[p.matIndex[i]], src = mats[i] });
            mr.lightProbeUsage = LightProbeUsage.Off;
            mr.reflectionProbeUsage = ReflectionProbeUsage.BlendProbes;
        }
        // collision: lower body box (bumper to bumper) + cabin box, real dims
        var bc = root.AddComponent<BoxCollider>();
        bc.center = new Vector3(0f, m.height * 0.32f, 0f);
        bc.size = new Vector3(m.width * 0.88f, m.height * 0.55f, m.length * 0.98f);
        var cab = new GameObject("cabin_col");
        cab.transform.SetParent(root.transform, false);
        var cc = cab.AddComponent<BoxCollider>();
        cc.center = new Vector3(0f, m.height * 0.77f, -m.length * 0.04f);
        cc.size = new Vector3(m.width * 0.70f, m.height * 0.42f, m.length * 0.48f);
        if (paint.HasValue && m.spec.paintable) SetPaint(root, paint.Value);
        root.AddComponent<CarLamps>();
        return root;
    }

    public static Color RandomPaint(Spec s)
    {
        var pal = s != null && s.kind == Kind.Luxury ? LuxuryPalette : StreetPalette;
        return pal[UnityEngine.Random.Range(0, pal.Length)];
    }

    // Repaints every body-paint material slot of a car built by Build().
    public static void SetPaint(GameObject car, Color c)
    {
        var info = car.GetComponent<CarInfo>();
        if (info == null || info.model == null) return;
        var m = info.model;
        info.paint = c;
        foreach (var r in car.GetComponentsInChildren<MeshRenderer>())
        {
            var mats = r.sharedMaterials;
            bool changed = false;
            for (int i = 0; i < mats.Length; i++)
            {
                int k = Array.IndexOf(m.mats, mats[i]);
                if (k < 0)
                {
                    // already a paint instance: map back through its source
                    var src = info.SourceOf(mats[i]);
                    if (src == null) continue;
                    k = Array.IndexOf(m.mats, src);
                    if (k < 0) continue;
                }
                if (m.matCat[k] != 1) continue;
                mats[i] = PaintInstance(m.mats[k], c, info);
                changed = true;
            }
            if (changed) r.sharedMaterials = mats;
        }
    }

    static Material PaintInstance(Material src, Color c, CarInfo info)
    {
        long key = ((long)src.GetInstanceID() << 24) ^ ((long)(c.r * 255) << 16) ^ ((long)(c.g * 255) << 8) ^ (long)(c.b * 255);
        Material inst;
        if (!paintCache.TryGetValue(key, out inst) || inst == null)
        {
            inst = new Material(src) { name = src.name + "_paint" };
            // keep the livery/texture detail, replace the base tint
            inst.color = new Color(c.r, c.g, c.b, 1f);
            if (inst.HasProperty("_MainTex") && inst.GetTexture("_MainTex") != null)
            {
                // textured paint: a light base texture tinted by the colour
                inst.color = new Color(Mathf.Clamp01(c.r * 1.05f), Mathf.Clamp01(c.g * 1.05f), Mathf.Clamp01(c.b * 1.05f), 1f);
            }
            // clear coat: metallic flake on mid colours, glossy everywhere
            float lum = c.r * 0.3f + c.g * 0.59f + c.b * 0.11f;
            if (inst.HasProperty("_Glossiness")) inst.SetFloat("_Glossiness", 0.86f);
            if (inst.HasProperty("_Metallic")) inst.SetFloat("_Metallic", lum > 0.85f || lum < 0.05f ? 0.15f : 0.45f);
            paintCache[key] = inst;
        }
        info.RememberSource(inst, src);
        return inst;
    }

    // Wheel pivots in the built hierarchy (null entries when a model has none).
    public static Transform[] Wheels(GameObject car)
    {
        var v = car.transform.Find("visual");
        if (v == null) return new Transform[0];
        var list = new List<Transform>();
        foreach (var n in new[] { "Wheel_FL", "Wheel_FR", "Wheel_RL", "Wheel_RR" })
        {
            var t = v.Find(n);
            if (t != null) list.Add(t);
        }
        return list.ToArray();
    }
}

// Per-instance info on a built car.
public class CarInfo : MonoBehaviour
{
    public string id;
    public CarLibrary.Model model;
    public Color paint = Color.white;
    public struct LampSlot { public MeshRenderer r; public int slot; public byte zone; public sbyte side; public Material src; }
    public readonly List<LampSlot> lampSlots = new List<LampSlot>();
    readonly Dictionary<Material, Material> sources = new Dictionary<Material, Material>();
    public void RememberSource(Material inst, Material src) { sources[inst] = src; }
    public Material SourceOf(Material inst) { Material s; return inst != null && sources.TryGetValue(inst, out s) ? s : null; }
    public float Length { get { return model != null ? model.length : 4.7f; } }
    public float Width { get { return model != null ? model.width : 1.9f; } }
    public float Height { get { return model != null ? model.height : 1.45f; } }
    public float WheelRadius { get { return model != null ? model.wheelR : 0.33f; } }
    public float Wheelbase { get { return model != null ? model.wheelbase : 2.8f; } }
}
