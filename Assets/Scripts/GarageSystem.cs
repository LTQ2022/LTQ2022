using System.Collections.Generic;
using UnityEngine;

// =====================================================================
// 车库 GarageSystem (ai2-traffic, 2026-12-15).
// The player's luxury cars (CarLibrary specs with garage=1, real models):
//   * parked at the roadside next to the spawn when the 深城 map starts
//     (outer kerb lane of 深南大道 eastbound, behind and ahead of the spawn,
//     7 m bays like real roadside parking) -- toggle GarageSettings.ParkAtSpawn;
//   * or summoned from the 车库 settings page (one car, chosen colour).
// Traffic treats parked cars like any obstacle: it brakes behind them and
// changes lane, never drives through them.
//
// WIRING (Rabbit, GameMain):
//   1. 深城 map built:   GarageSystem.SpawnParked()  -> List<GameObject> of parked cars
//      (each a CarLibrary car: root/visual/Body+Wheel_FL..RR, BoxCollider body on the root,
//      CarInfo with real length/width/height/wheel radius/wheelbase + CarLibrary.Spec with
//      real mass, power, top speed and 0-100). Register each as a fleet Vehicle
//      (id = CarInfo.id, name = Spec.name, accel/top from Spec) so the player can get in;
//      paint via CarLibrary.SetPaint(go, colour) (only the body-paint slots change).
//   2. settings: add a tab "车库" that calls GarageSystem.DrawPage(x, y, w, u) (returns the height used).
//   3. each frame: if (GarageSystem.TakeSummon(out id, out colour)) -> build/move that car next to
//      the player (GarageSystem.Summon(id, colour, playerPos, playerYawDeg) does the placing).
//   4. leaving 深城: GarageSystem.ClearParked()
// =====================================================================
public static class GarageSettings
{
    public static bool ParkAtSpawn
    {
        get { return PlayerPrefs.GetInt("garage_park", 1) != 0; }
        set { PlayerPrefs.SetInt("garage_park", value ? 1 : 0); PlayerPrefs.Save(); }
    }

    public static Color ColourFor(string id, Color fallback)
    {
        string k = "garage_col_" + id;
        if (!PlayerPrefs.HasKey(k)) return fallback;
        Color c;
        return ColorUtility.TryParseHtmlString("#" + PlayerPrefs.GetString(k), out c) ? c : fallback;
    }

    public static void SaveColour(string id, Color c)
    {
        PlayerPrefs.SetString("garage_col_" + id, ColorUtility.ToHtmlStringRGB(c));
        PlayerPrefs.Save();
    }
}

public static class GarageSystem
{
    static readonly List<GameObject> parked = new List<GameObject>();
    static string pendingId; static Color pendingColour; static bool pending;
    static int selected = -1;
    static Vector2 scroll;
    static GUIStyle rowStyle, noteStyle, headStyle;
    static readonly Dictionary<int, Texture2D> swatches = new Dictionary<int, Texture2D>();

    public static IList<GameObject> Parked { get { return parked; } }

    static List<CarLibrary.Spec> GarageCars()
    {
        var l = new List<CarLibrary.Spec>();
        // settings list: all 31 cars, luxury first, then street cars, then police / SWAT
        foreach (var k in new[] { CarLibrary.Kind.Luxury, CarLibrary.Kind.Car, CarLibrary.Kind.Police, CarLibrary.Kind.Swat })
            foreach (var s in CarLibrary.All) if (s.kind == k) l.Add(s);
        return l;
    }

    static List<CarLibrary.Spec> ParkCars()
    {
        var l = new List<CarLibrary.Spec>();
        foreach (var s in CarLibrary.All) if (s.garage) l.Add(s);
        return l;
    }

    static string GroupName(CarLibrary.Kind k)
    {
        switch (k) { case CarLibrary.Kind.Luxury: return "豪车"; case CarLibrary.Kind.Car: return "普通车"; default: return "警车 / 特警"; }
    }

    // ---------------------------------------------------------------- parked at spawn
    public static List<GameObject> SpawnParked()
    {
        ClearParked();
        if (!GarageSettings.ParkAtSpawn) return new List<GameObject>(parked);
        var specs = ParkCars();
        // 深南大道 eastbound, outer kerb lane (15.25 m from the centre line); the
        // spawn lane is 8.25 m out, so the bays are 7.0 m to the right of it.
        var spawn = ShenzhenBuilder.CarSpawn;
        float yaw = ShenzhenBuilder.CarYawDeg;
        var fwd = Quaternion.Euler(0f, yaw, 0f) * Vector3.forward;
        var right = Quaternion.Euler(0f, yaw, 0f) * Vector3.right;
        const float bay = 7.0f;                  // real parallel-parking bay length
        float start = -bay * (specs.Count / 2);  // centred on the spawn
        for (int i = 0; i < specs.Count; i++)
        {
            var s = specs[i];
            var pos = spawn + right * 7.0f + fwd * (start + i * bay);
            var go = Place(s, GarageSettings.ColourFor(s.id, DefaultColour(s, i)), pos, yaw);
            if (go != null) parked.Add(go);
        }
        Debug.Log("GARAGE parked=" + parked.Count);
        return new List<GameObject>(parked);
    }

    static Color DefaultColour(CarLibrary.Spec s, int i)
    {
        var pal = CarLibrary.LuxuryPalette;
        return pal[(i * 5 + 3) % pal.Length];
    }

    static GameObject Place(CarLibrary.Spec s, Color c, Vector3 pos, float yawDeg)
    {
        var go = CarLibrary.Build(s.id, s.paintable ? (Color?)c : null);
        if (go == null) return null;
        RaycastHit hit;
        if (Physics.Raycast(pos + Vector3.up * 5f, Vector3.down, out hit, 20f, 1 << 11, QueryTriggerInteraction.Ignore)) pos.y = hit.point.y;
        go.transform.SetPositionAndRotation(pos, Quaternion.Euler(0f, yawDeg, 0f));
        go.name = "Garage_" + s.id;
        return go;
    }

    public static void ClearParked()
    {
        foreach (var g in parked) if (g != null) Object.Destroy(g);
        parked.Clear();
    }

    // ---------------------------------------------------------------- summon
    public static bool TakeSummon(out string id, out Color colour)
    {
        id = pendingId; colour = pendingColour;
        if (!pending) return false;
        pending = false;
        return true;
    }

    // Puts the car (the parked one if it exists, else a new one) 4 m to the
    // player's right, facing the player's heading, on free ground.
    public static GameObject Summon(string id, Color colour, Vector3 playerPos, float playerYawDeg)
    {
        var s = CarLibrary.GetSpec(id);
        if (s == null) return null;
        GameObject go = null;
        foreach (var g in parked) if (g != null && g.GetComponent<CarInfo>() != null && g.GetComponent<CarInfo>().id == id) { go = g; break; }
        var rot = Quaternion.Euler(0f, playerYawDeg, 0f);
        var pos = playerPos + rot * new Vector3(4.0f, 0f, 2.0f);
        // slide forward until the bay is clear of cars, walls and people
        for (int k = 0; k < 8; k++)
        {
            if (!Physics.CheckBox(pos + Vector3.up * 1.0f, new Vector3(1.1f, 0.7f, 2.6f), rot, TrafficSystem.SweepMask, QueryTriggerInteraction.Ignore)) break;
            pos += rot * Vector3.forward * 3f;
        }
        if (go == null) { go = Place(s, colour, pos, playerYawDeg); if (go != null) parked.Add(go); }
        else
        {
            RaycastHit hit;
            if (Physics.Raycast(pos + Vector3.up * 5f, Vector3.down, out hit, 20f, 1 << 11, QueryTriggerInteraction.Ignore)) pos.y = hit.point.y;
            go.transform.SetPositionAndRotation(pos, rot);
            if (s.paintable) CarLibrary.SetPaint(go, colour);
        }
        GarageSettings.SaveColour(id, colour);
        return go;
    }

    // ---------------------------------------------------------------- settings page (IMGUI)
    // Returns the height used. u = UI scale (same as GameMain's tabs).
    public static float DrawPage(float x, float y, float w, float u)
    {
        if (rowStyle == null)
        {
            var font = Resources.Load<Font>("NotoSubset");
            rowStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, font = font };
            noteStyle = new GUIStyle(GUI.skin.label) { wordWrap = true, font = font };
            headStyle = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, font = font };
            rowStyle.normal.textColor = Color.white; noteStyle.normal.textColor = new Color(1f, 1f, 1f, 0.7f); headStyle.normal.textColor = Color.white;
        }
        rowStyle.fontSize = Mathf.RoundToInt(14f * u); noteStyle.fontSize = Mathf.RoundToInt(12f * u); headStyle.fontSize = Mathf.RoundToInt(13f * u);
        float y0 = y;
        var cars = GarageCars();
        GUI.Label(new Rect(x, y, w, 20f * u), "车库（31 辆）· 点车名选中，选颜色后点“召唤”", headStyle);
        y += 26f * u;
        // park-at-spawn toggle
        var tr = new Rect(x, y, w, 34f * u);
        LiquidGlassUI.DrawBar(tr, LiquidGlassUI.Layer.Bar, 0f, 0f, 1f);
        bool park = GarageSettings.ParkAtSpawn;
        if (GUI.Button(tr, "", GUIStyle.none)) GarageSettings.ParkAtSpawn = !park;
        GUI.Label(new Rect(tr.x + 14f * u, tr.y, tr.width - 28f * u, tr.height), "开局把豪车停在出生点路边：" + (park ? "开" : "关"), rowStyle);
        y += 40f * u;
        for (int i = 0; i < cars.Count; i++)
        {
            var s = cars[i];
            bool g0 = i == 0 || cars[i - 1].kind != s.kind;
            if (g0 && !(s.kind == CarLibrary.Kind.Swat && i > 0 && cars[i - 1].kind == CarLibrary.Kind.Police))
            {
                GUI.Label(new Rect(x, y, w, 22f * u), GroupName(s.kind), headStyle);
                y += 26f * u;
            }
            var r = new Rect(x, y, w, 38f * u);
            LiquidGlassUI.DrawBar(r, LiquidGlassUI.Layer.Bar, selected == i ? 0.6f : 0f, 0f, 1f);
            if (GUI.Button(r, "", GUIStyle.none)) selected = selected == i ? -1 : i;
            string sub = $"{s.powerKw * 1.341f:F0} 马力 · 0-100 {s.zeroTo100:F1} 秒 · 极速 {s.topKmh:F0} km/h · {s.massKg:F0} kg";
            GUI.Label(new Rect(r.x + 14f * u, r.y, r.width - 28f * u, r.height * 0.55f), s.name, rowStyle);
            GUI.Label(new Rect(r.x + 14f * u, r.y + r.height * 0.5f, r.width - 28f * u, r.height * 0.5f), sub, noteStyle);
            y += 44f * u;
            if (selected != i) continue;
            // colour swatches + summon
            var cur = GarageSettings.ColourFor(s.id, DefaultColour(s, i));
            var pal = CarLibrary.LuxuryPalette;
            int per = 6;
            float sw = (w - (per - 1) * 6f * u) / per;
            for (int k = 0; k < pal.Length; k++)
            {
                var cell = new Rect(x + (k % per) * (sw + 6f * u), y + (k / per) * (sw * 0.6f + 6f * u), sw, sw * 0.6f);
                var st = new GUIStyle(); st.normal.background = Swatch(pal[k]);
                if (s.paintable && GUI.Button(cell, "", st)) { cur = pal[k]; GarageSettings.SaveColour(s.id, cur); }
                if (s.paintable && Close(cur, pal[k])) GUI.Box(new Rect(cell.x, cell.yMax - 4f * u, cell.width, 4f * u), GUIContent.none);
            }
            y += ((pal.Length + per - 1) / per) * (sw * 0.6f + 6f * u) + 4f * u;
            var b = new Rect(x, y, w, 40f * u);
            LiquidGlassUI.DrawBar(b, LiquidGlassUI.Layer.Bar, 0f, 0f, 1f);
            if (GUI.Button(b, "", GUIStyle.none)) { pendingId = s.id; pendingColour = cur; pending = true; }
            GUI.Label(new Rect(b.x + 14f * u, b.y, b.width - 28f * u, b.height), "召唤 " + s.name + "（停到你身边）", rowStyle);
            y += 48f * u;
        }
        GUI.Label(new Rect(x, y, w, 40f * u), "数据为原厂公布值；车模来自 Sketchfab 免费模型（署名见“关于”）。", noteStyle);
        y += 44f * u;
        return y - y0;
    }

    static bool Close(Color a, Color b) { return Mathf.Abs(a.r - b.r) + Mathf.Abs(a.g - b.g) + Mathf.Abs(a.b - b.b) < 0.04f; }

    static Texture2D Swatch(Color c)
    {
        int key = ColorUtility.ToHtmlStringRGB(c).GetHashCode();
        Texture2D t;
        if (swatches.TryGetValue(key, out t) && t != null) return t;
        t = new Texture2D(1, 1); t.SetPixel(0, 0, c); t.Apply();
        swatches[key] = t;
        return t;
    }
}
