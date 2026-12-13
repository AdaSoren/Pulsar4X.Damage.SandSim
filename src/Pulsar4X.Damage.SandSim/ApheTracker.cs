using System;
using System.Linq;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core.Harness;
using SandSim.Core.Sim;

namespace Pulsar4X.Damage.SandSim;

/// <summary>
/// Follows an APHE penetrator (a <see cref="KineticHit"/> with an <see cref="KineticHit.InternalBurst"/>) through SandSim and
/// decides when and where its filler goes off. SandSim has no delayed events, so the engine steps the world in phases: up to
/// the burst, then it launches the burst (<see cref="InternalBurstPlanner"/>) and steps on.
/// <list type="bullet">
/// <item>Penetrator: all matter carrying the projectile's tag (its body, the particles it turns into on impact, and pieces of
/// it that re-form as bodies); its position and velocity are the mass-weighted mean (centre of mass) of that matter.</item>
/// <item>Contact: the first time SandSim marks the projectile's event as touching something (it starts in the empty margin, so
/// that is the hull). The contact time is the flight time to the first matter on its line (<see cref="HullProbe"/>), kept within
/// the step in which SandSim reported the contact.</item>
/// <item>Burst, whichever comes first: the fuze, <see cref="InternalBurstSpec.FuzeDelayS"/> after contact (the engine shortens
/// its step to land on it exactly); the penetrator at rest (centre-of-mass speed under 1% of the impact speed or 1 m/s: it goes
/// off where it stopped, as Pulsar's simple engine does); the penetrator leaving the ship's box (it goes off at the edge, where it
/// leaves the ship, as the simple engine bursts at its exit point); or the hit's simulated-time cap
/// (<c>sand.maxEventSimS</c> after launch) reached first. A penetrator stopped in the armour therefore goes off in the armour.</item>
/// <item>No contact (the line passes through gaps and out of the grid): the fuze never arms and there is no burst (noted).</item>
/// <item>Tagged matter gone (vaporised and dispersed, or merged into the grid): the last position and velocity seen are kept.</item>
/// </list>
/// </summary>
internal sealed class ApheTracker
{
    /// <summary>A penetrator moving slower than this share of its impact speed (or <see cref="RestMs"/>) is at rest.</summary>
    public const double RestFraction = 0.01;
    public const double RestMs = 1;

    readonly Simulation _sim;
    readonly SimEvent _event;
    readonly int _tag;
    readonly double _launchMass;
    readonly double? _contactEstimateS;
    readonly Rect2d _exitBox;

    public InternalBurstSpec Burst { get; }
    public double LaunchSpeedMs { get; }
    public Vec2d Line { get; }
    public Vec2d PositionM { get; private set; }
    public Vec2d VelocityMs { get; private set; }
    public double? ContactS { get; private set; }
    public double? FuzeS => ContactS is { } c ? c + Math.Max(0, Burst.FuzeDelayS) : null;
    public bool Fired { get; private set; }

    /// <summary>Armed (contact made) and not yet fired.</summary>
    public bool Waiting => ContactS != null && !Fired;

    ApheTracker(Simulation sim, SimEvent ev, int tag, double launchMass, InternalBurstSpec burst, double speed, Vec2d line, Vec2d start,
        double? contactEstimateS, Rect2d exitBox)
    {
        _sim = sim;
        _event = ev;
        _tag = tag;
        _launchMass = launchMass;
        Burst = burst;
        LaunchSpeedMs = speed;
        Line = line;
        PositionM = start;
        VelocityMs = line * speed;
        _contactEstimateS = contactEstimateS;
        _exitBox = exitBox;
    }

    /// <summary>A tracker for the projectile event <paramref name="eventId"/> just launched from <paramref name="spec"/>; null when
    /// SandSim did not make a projectile body for it.</summary>
    public static ApheTracker? Start(Simulation sim, int eventId, InternalBurstSpec burst, ProjectileSpec spec, ScenePlan plan, HullProbe? probe)
    {
        var ev = sim.Events.FirstOrDefault(e => e.Id == eventId);
        var body = ev?.Owned.FirstOrDefault(b => b.Kind == BodyKind.Projectile) ?? ev?.Owned.FirstOrDefault();
        if (ev == null || body == null)
            return null;
        double a = spec.DirectionDeg * Math.PI / 180;
        var line = new Vec2d(Math.Cos(a), Math.Sin(a));
        var start = new Vec2d(body.X, body.Y);
        double? contact = null;
        if (probe != null && spec.SpeedMs > 0)
        {
            double reach = Math.Max(plan.ContentBoundsM.Width, plan.ContentBoundsM.Height) * 2 + 2 * plan.MarginM;
            if (probe(start, line, reach) is { } dist)
                contact = sim.Time + Math.Max(0, dist - spec.RadiusM) / spec.SpeedMs;
        }
        double half = 0.5 * plan.CellM;
        var box = plan.ContentBoundsM;
        var exitBox = new Rect2d(box.X - half, box.Y - half, box.Width + 2 * half, box.Height + 2 * half);
        return new ApheTracker(sim, ev, body.Tag, Math.Max(body.Mass, 1e-30), burst, spec.SpeedMs, line, start, contact, exitBox);
    }

    /// <summary>The next outer step: <paramref name="stepS"/>, shortened to land on the fuze time.</summary>
    public double NextStep(double nowS, double stepS)
        => FuzeS is { } f && !Fired && f - nowS > 1e-9 ? Math.Min(stepS, f - nowS) : stepS;

    /// <summary>Reads the penetrator after a step from <paramref name="beforeS"/> to the world's time; the reason it goes off now
    /// ("fuze", "rest" or "exit"), or null.</summary>
    public string? Observe(double beforeS)
    {
        if (Fired)
            return null;
        double now = _sim.Time;
        Sample();
        if (ContactS == null)
        {
            if (!_event.Contacted)
                return null;
            ContactS = _contactEstimateS is { } c ? Math.Clamp(c, beforeS, now) : now;
        }
        if (FuzeS is { } fuze && now >= fuze - 1e-9)
            return "fuze";
        if (!Inside(PositionM))
        {
            PositionM = Clamp(PositionM);
            return "exit";
        }
        if (VelocityMs.Length < Math.Max(RestMs, RestFraction * LaunchSpeedMs))
            return "rest";
        return null;
    }

    public void MarkFired() => Fired = true;

    void Sample()
    {
        double m = 0, x = 0, y = 0, px = 0, py = 0;
        var p = _sim.P;
        for (int i = 0; i < p.Count; i++)
        {
            if (p.Tag[i] != _tag || (p.Flags[i] & PFlags.Dead) != 0)
                continue;
            double mi = p.M[i];
            m += mi; x += mi * p.X[i]; y += mi * p.Y[i]; px += mi * p.Vx[i]; py += mi * p.Vy[i];
        }
        foreach (var b in _sim.Bodies)
        {
            if (b.Tag != _tag)
                continue;
            double mb = b.Mass;
            m += mb; x += mb * b.X; y += mb * b.Y; px += mb * b.Vx; py += mb * b.Vy;
        }
        // Too little of it left to say where it is: keep the last reading.
        if (!(m > 1e-3 * _launchMass))
            return;
        PositionM = new Vec2d(x / m, y / m);
        VelocityMs = new Vec2d(px / m, py / m);
    }

    bool Inside(Vec2d q) => q.X >= _exitBox.X && q.X <= _exitBox.MaxX && q.Y >= _exitBox.Y && q.Y <= _exitBox.MaxY;

    Vec2d Clamp(Vec2d q) => new(Math.Clamp(q.X, _exitBox.X, _exitBox.MaxX), Math.Clamp(q.Y, _exitBox.Y, _exitBox.MaxY));
}
