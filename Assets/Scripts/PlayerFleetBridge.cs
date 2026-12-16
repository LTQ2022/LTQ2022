using System.Collections.Generic;
using UnityEngine;

// Drivable luxury cars, same path as the M4 (ai2-traffic, 2026-12-16).
//
// Every garage car in Resources/Traffic/catalog.txt (garage=1) becomes a fleet vehicle
// exactly like the M4: GameMain.MakeVehicle(...) with a visual template whose wheel
// pivots are named Wheel_FL/FR/RL/RR (Fleet.RegisterWheels finds them, steer + spin),
// lamps from the model's own lenses (CarLamps), paint via CarLibrary.SetPaint.
//
// Hook for Rabbit (GameMain.BuildFleet, after the existing MakeVehicle calls):
//
//     foreach (var e in PlayerFleetBridge.Entries())
//     {
//         var v = MakeVehicle(e.id, e.name, e.Template(), e.accel, e.top, e.brake, e.revmax, e.steerDrop,
//                             e.colSize, e.colCenter, PlayerFleetBridge.ParkSpot(fleet.Count), 0f);
//         v.steerMaxRad = e.steerMaxRad;
//         PlayerFleetBridge.Attach(v.visual);          // lamps + rim sync
//     }
//     per frame for the driven car: PlayerFleetBridge.DriveLamps(v.visual, braking, reversing, indicator, hazard);
//
// Paint (settings colour picker): CarLibrary.SetPaint(v.visual.gameObject, colour).
// Numbers are the real cars' figures scaled on the M4's own tuning
// (M4: 0-100 3.9 s -> accel 11.5, 302 km/h -> top 83.9 m/s, steer 0.56 rad at 2.86 m wheelbase).
public static class PlayerFleetBridge
{
    public class Entry
    {
        public string id, name;
        public float accel, top, brake = 14f, revmax = 10f, steerDrop = 0.085f, steerMaxRad;
        public Vector3 colSize, colCenter;
        GameObject template;

        // hidden template the fleet instantiates (built once from the converted model)
        public GameObject Template()
        {
            if (template != null) return template;
            template = CarLibrary.Build(id, null);
            if (template == null) return null;
            // keep the template out of the world: park it under an inactive holder
            template.transform.SetParent(Holder(), false);
            return template;
        }
    }

    static Transform holder;
    static Transform Holder()
    {
        if (holder == null)
        {
            var go = new GameObject("PlayerFleetTemplates");
            go.SetActive(false);
            Object.DontDestroyOnLoad(go);
            holder = go.transform;
        }
        return holder;
    }

    public static List<Entry> Entries()
    {
        var list = new List<Entry>();
        foreach (var s in CarLibrary.All)
        {
            if (!s.garage) continue;
            var m = CarLibrary.GetModel(s.id);
            if (m == null) continue;
            float t = Mathf.Max(2.0f, s.zeroTo100);
            var e = new Entry
            {
                id = "lux_" + s.id,
                name = s.name,
                accel = 44.85f / t,                       // M4: 11.5 * 3.9 s
                top = s.topKmh / 3.6f,
                // heavier cars stop a little longer (M4 1600 kg = 14)
                brake = Mathf.Clamp(14f * Mathf.Sqrt(1600f / Mathf.Max(1000f, s.massKg)), 11.5f, 15f),
                steerMaxRad = Mathf.Clamp(0.56f * 2.86f / Mathf.Max(2.3f, m.wheelbase), 0.46f, 0.62f),
                colSize = new Vector3(m.width * 0.92f, Mathf.Clamp(m.height * 0.5f, 0.6f, 1.0f), m.length),
                colCenter = new Vector3(0f, Mathf.Clamp(m.height * 0.36f, 0.45f, 0.7f), 0f),
            };
            e.id = s.id;   // keep the catalog id: save/summon/UI all use it
            list.Add(e);
        }
        return list;
    }

    // a row of bays next to the existing fleet (Rabbit: replace with real parking spots)
    public static Vector3 ParkSpot(int index)
    {
        return new Vector3(-9.6f, 0.05f, 21.5f + 6.5f * (index - 5));
    }

    // each frame while the player drives one of these (GameMain already knows brake / reverse /
    // indicator state for the M4's CarLights): the model's own lenses light up the same way
    public static void DriveLamps(Transform visual, bool brake, bool reverse, int indicator, bool hazard)
    {
        var l = visual != null ? visual.GetComponent<CarLamps>() : null;
        if (l == null) return;
        l.Brake = brake; l.Reverse = reverse; l.Indicator = indicator; l.Hazard = hazard;
    }

    // lamps (brake / indicator / reverse / night) + rims following tyres
    public static void Attach(Transform visual)
    {
        if (visual == null) return;
        if (visual.GetComponent<CarLamps>() == null) visual.gameObject.AddComponent<CarLamps>();
        WheelRimSync.Attach(visual);
    }
}
