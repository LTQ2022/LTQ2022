// Momentum/breakaway check of ImpactFeedback.Resolve for the 2026-12-14
// knockables (same call GameMain.ResolveCarContact makes): M4 1600 kg,
// head-on, contact at bumper height 0.5 m. Prints post-impact speed.
using System;
using UnityEngine;
class PropCheck
{
    static float Post(ImpactFeedback.PropKind k, float kmh, float mass, float h, float len, out bool broke, out float propV)
    {
        var sp = ImpactFeedback.Spec(k); if (mass > 0) sp.mass = mass; if (h > 0) sp.height = h; if (len > 0) sp.length = len;
        float m = ImpactFeedback.VehicleMassKg("m4"), I = ImpactFeedback.YawInertia(m, 4.79f, 1.82f);
        var carP = new Vector3(0, 0.5f, 0); var fwd = Vector3.forward;
        var piv = new Vector3(0, 0, 2.5f); var pt = new Vector3(0, 0.5f, 2.4f);
        float v = kmh / 3.6f;
        broke = v >= sp.breakVn;
        var ci = new ImpactFeedback.ContactIn { carVel = fwd * v, carMass = m, carInertia = I, carCom = carP, normal = -fwd, point = pt };
        if (broke)
        {
            ci.otherInvMass = ImpactFeedback.PropInvMassAt(sp, ImpactFeedback.PropInertia(sp), piv, 0f, pt, -fwd);
            ci.restitution = sp.restitution; ci.friction = sp.friction; ci.shearImpulse = sp.shear;
        }
        else { ci.restitution = ImpactFeedback.WallRestitution(v); ci.friction = ImpactFeedback.WallFriction; }
        var co = ImpactFeedback.Resolve(ci);
        propV = broke ? (co.impulse.magnitude - co.shearUsed) / sp.mass : 0f;
        return (v + co.dvCar.z) * 3.6f;
    }
    static void Main()
    {
        Console.WriteLine("kind            mass   km/h  -> after km/h   broke  propCoM v0 m/s(momentum part)");
        void Row(string n, ImpactFeedback.PropKind k, float mass, float h, float len, float kmh)
        {
            float a = Post(k, kmh, mass, h, len, out bool b, out float pv);
            Console.WriteLine($"{n,-14} {mass,5:F0} {kmh,6:F0} -> {a,7:F1}  {(b ? "YES" : "no (rigid)"),-10} {pv,5:F2}");
        }
        foreach (var kmh in new[] { 12f, 20f, 40f, 60f, 80f }) Row("guardrail", ImpactFeedback.PropKind.GuardRail, 45f, 0.76f, 2.7f, kmh);
        foreach (var kmh in new[] { 12f, 20f, 40f, 60f }) Row("fence 1.1m", ImpactFeedback.PropKind.Fence, 28f, 1.1f, 2.5f, kmh);
        foreach (var kmh in new[] { 20f, 60f }) Row("lot fence 1.8m", ImpactFeedback.PropKind.Fence, 38f, 1.8f, 3.0f, kmh);
        foreach (var kmh in new[] { 30f, 39f, 41f, 50f, 60f, 80f }) Row("signal SZ", ImpactFeedback.PropKind.TrafficLight, 330f, 6.5f, 0.24f, kmh);
        foreach (var kmh in new[] { 50f }) Row("signal NC", ImpactFeedback.PropKind.TrafficLight, 251f, 5.2f, 0.24f, kmh);
        foreach (var kmh in new[] { 50f }) Row("signal default", ImpactFeedback.PropKind.TrafficLight, 300f, 6.5f, 0.24f, kmh);
        foreach (var kmh in new[] { 50f, 60f }) Row("lamp SZ", ImpactFeedback.PropKind.Lamp, 170f, 10f, 0f, kmh);
    }
}
