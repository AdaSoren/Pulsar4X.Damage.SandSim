using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using SandSim.Core.Sim;

namespace Pulsar4X.Damage.SandSim;

/// <summary>
/// The engine's settings, read from <see cref="Abstractions.DamageEngineContext.Options"/> (keys prefixed "sand.", case-insensitive;
/// plus the general "threads" key) and <see cref="Abstractions.DamageEngineContext.ThreadCount"/>. Unknown keys are ignored; a "sand." key that names a
/// SandSim <see cref="SimConfig"/> property (for instance "sand.DustMaxMassKg") sets that property.
/// </summary>
public sealed class SandSimOptions
{
    public const string Prefix = "sand.";

    /// <summary>
    /// Threads SandSim may use (its worker cap). Always at least 1. Order: "threads", else "sand.threads", else the context's
    /// ThreadCount (0 or less = auto (<see cref="AutoThreads"/>), 1 or more = that count). "auto" or 0 means auto.
    /// </summary>
    public int Threads { get; set; } = AutoThreads;

    /// <summary>Most threads "auto" picks (<see cref="AutoThreads"/>). An explicit count is not capped.</summary>
    public const int AutoThreadsCap = 6;

    /// <summary>
    /// Auto thread count: the machine's logical processors, at most <see cref="AutoThreadsCap"/> (6). SandSim's gas and event
    /// passes stop gaining past about the performance-core count, and on hybrid CPUs (an i7-13620H has 6 performance cores
    /// and 16 logical processors) more threads land on efficiency cores and hyper-threads and slow each pass down. A caller
    /// that has measured its machine (Pulsar's per-CPU tuner) passes an explicit count, which is used as given.
    /// </summary>
    public static int AutoThreads => Math.Clamp(Environment.ProcessorCount, 1, AutoThreadsCap);

    /// <summary>"sand.cellM": base cell size in metres. 0: the scene's CellHintM, capped at <see cref="ScenePlan.DefaultMaxCellM"/> (0.15 m).</summary>
    public double CellM { get; set; }

    /// <summary>"sand.maxCells": the grid is coarsened until it has at most this many cells.</summary>
    public int MaxCells { get; set; } = 250_000;

    /// <summary>"sand.marginM": empty space round the ship, metres. 0: max(4 cells, 1 m).</summary>
    public double MarginM { get; set; }

    /// <summary>"sand.maxEventSimS": most simulated time one hit is stepped for, seconds.</summary>
    public double MaxEventSimS { get; set; } = 0.02;

    /// <summary>"sand.settleS": simulated time stepped after a projectile has crossed the ship, seconds.</summary>
    public double SettleS { get; set; } = 0.004;

    /// <summary>
    /// "sand.maxBeamPulseS": longest simulated beam pulse, seconds. A longer <see cref="Abstractions.BeamHit.DurationS"/> (Pulsar's
    /// beam weapons fire one-second pulses) is compressed to this with its energy kept. Kept below <see cref="MaxEventSimS"/>.
    /// </summary>
    public double MaxBeamPulseS { get; set; } = 0.01;

    /// <summary>
    /// "sand.blastWatchS": simulated time a blast (a <see cref="Abstractions.BlastHit"/>, or an APHE round's internal burst) is
    /// stepped after it goes off, seconds, plus <see cref="SettleS"/>, capped at <see cref="MaxEventSimS"/>. SandSim keeps a blast
    /// event "running" for 50 ms of wall checks; the engine stops on this instead (the event carries on into the next hit).
    /// </summary>
    public double BlastWatchS { get; set; } = 0.008;

    /// <summary>"sand.stepS": outer step, seconds (the wall-time budget and cancellation are checked between steps).</summary>
    public double StepS { get; set; } = 2.5e-4;

    /// <summary>"sand.maxWallS": the engine's own wall-time cap per resolve, seconds (0: none). Pulsar's watchdog is 30 s.</summary>
    public double MaxWallS { get; set; } = 20;

    /// <summary>"sand.destroyedBelow": a slot whose health falls below this is reported destroyed (health 0).</summary>
    public double DestroyedBelow { get; set; } = 0.01;

    /// <summary>"sand.projectileMaterial": SandSim material of a projectile with no (usable) material key.</summary>
    public string ProjectileMaterial { get; set; } = "steel";

    /// <summary>"sand.strengthFromProfile": scale each block's bond strength by its profile's tensile strength over the SandSim material's.</summary>
    public bool StrengthFromProfile { get; set; } = true;

    /// <summary>"sand.priorWeakens": a damaged slot's bonds are weakened in proportion to its prior health.</summary>
    public bool PriorWeakens { get; set; } = true;

    /// <summary>"sand.highFidelity": SandSim's SimConfig.HighFidelity() settings (slower, finer).</summary>
    public bool HighFidelity { get; set; }

    /// <summary>
    /// "sand.reportArmor": which armour plates a result reports (as <see cref="Abstractions.ComponentDamage"/> under their own slot
    /// ids). "auto" (null, the default): when no prior state is given, or the prior state names the plate. Pulsar's prior state names
    /// only component slots, and the conformance suite expects every reported slot to be named in a given prior state, so in game
    /// "auto" reports no armour. "true": every armour plate whose health changed. "false": none.
    /// </summary>
    public bool? ReportArmor { get; set; }

    /// <summary>"sand.native": use the C core (libsandsim_c) when it loads. False runs the C# kernels.</summary>
    public bool Native { get; set; } = true;

    /// <summary>"sand.dataDir": folder of SandSim's Data/*.json. Empty: the Data folder beside SandSim.Core.dll.</summary>
    public string? DataDir { get; set; }

    /// <summary>"sand.&lt;SimConfig property&gt;" settings, applied to SandSim's SimConfig after <see cref="HighFidelity"/>.</summary>
    public Dictionary<string, string> SimConfig { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Keys that were ignored (no such setting, or a value that would not parse), for the log.</summary>
    public List<string> Ignored { get; } = new();

    static readonly Dictionary<string, PropertyInfo> SimConfigProperties = BuildSimConfigProperties();

    static Dictionary<string, PropertyInfo> BuildSimConfigProperties()
    {
        var d = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in typeof(SimConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            if (p.CanWrite && (p.PropertyType == typeof(float) || p.PropertyType == typeof(double) || p.PropertyType == typeof(int)
                               || p.PropertyType == typeof(bool) || p.PropertyType == typeof(string)))
                d[p.Name] = p;
        return d;
    }

    /// <summary>Reads the options. Never throws: a bad value is noted in <see cref="Ignored"/> and the default kept.</summary>
    public static SandSimOptions Parse(IReadOnlyDictionary<string, string>? options, int threadCount)
    {
        var o = new SandSimOptions();
        string? generic = null, sand = null;
        if (options != null)
        {
            foreach (var (rawKey, value) in options)
            {
                if (rawKey == null)
                    continue;
                if (string.Equals(rawKey.Trim(), "threads", StringComparison.OrdinalIgnoreCase))
                {
                    generic = value;
                    continue;
                }
                if (!rawKey.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
                    continue; // another engine's option, or a general one
                string key = rawKey.Substring(Prefix.Length);
                if (key.Equals("threads", StringComparison.OrdinalIgnoreCase))
                {
                    sand = value;
                    continue;
                }
                bool ok = key.ToLowerInvariant() switch
                {
                    "cellm" => Double(value, 0, 100, v => o.CellM = v),
                    "maxcells" => Int(value, 1000, 50_000_000, v => o.MaxCells = v),
                    "marginm" => Double(value, 0, 1000, v => o.MarginM = v),
                    "maxeventsims" => Double(value, 1e-6, 10, v => o.MaxEventSimS = v),
                    "maxbeampulses" => Double(value, 1e-6, 10, v => o.MaxBeamPulseS = v),
                    "settles" => Double(value, 0, 10, v => o.SettleS = v),
                    "blastwatchs" => Double(value, 0, 10, v => o.BlastWatchS = v),
                    "steps" => Double(value, 1e-7, 1, v => o.StepS = v),
                    "maxwalls" => Double(value, 0, 1e6, v => o.MaxWallS = v),
                    "destroyedbelow" => Double(value, 0, 1, v => o.DestroyedBelow = v),
                    "projectilematerial" => Text(value, v => o.ProjectileMaterial = v),
                    "strengthfromprofile" => Bool(value, v => o.StrengthFromProfile = v),
                    "priorweakens" => Bool(value, v => o.PriorWeakens = v),
                    "reportarmor" => string.Equals(value?.Trim(), "auto", StringComparison.OrdinalIgnoreCase)
                        ? Text("auto", _ => o.ReportArmor = null)
                        : Bool(value!, v => o.ReportArmor = v),
                    "highfidelity" => Bool(value, v => o.HighFidelity = v),
                    "native" => Bool(value, v => o.Native = v),
                    "datadir" => Text(value, v => o.DataDir = v),
                    _ => SimConfigKey(o, key, value),
                };
                if (!ok)
                    o.Ignored.Add(rawKey);
            }
        }

        // Threads: "threads" wins over "sand.threads" when it is usable; a bad value is noted and the next source is used.
        int? chosen = null;
        if (generic != null)
        {
            chosen = ParseThreads(generic);
            if (chosen == null) o.Ignored.Add("threads");
        }
        if (chosen == null && sand != null)
        {
            chosen = ParseThreads(sand);
            if (chosen == null) o.Ignored.Add("sand.threads");
        }
        o.Threads = chosen ?? (threadCount >= 1 ? threadCount : AutoThreads);
        return o;
    }

    /// <summary>"auto" (any case) or 0 gives <see cref="AutoThreads"/>; 1..1024 gives that count; anything else is null (unusable).</summary>
    static int? ParseThreads(string? value)
    {
        string v = value?.Trim() ?? "";
        if (v.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return AutoThreads;
        if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) || n < 0 || n > 1024)
            return null;
        return n == 0 ? AutoThreads : n;
    }

    static bool SimConfigKey(SandSimOptions o, string key, string value)
    {
        if (!SimConfigProperties.TryGetValue(key, out var p) || !TryConvert(p.PropertyType, value, out _))
            return false;
        o.SimConfig[p.Name] = value;
        return true;
    }

    /// <summary>Applies the SandSim settings to a <see cref="SimConfig"/> (HighFidelity first, then "sand.&lt;property&gt;" keys, then Native).</summary>
    public void ApplyTo(SimConfig cfg)
    {
        if (HighFidelity)
            cfg.HighFidelity();
        foreach (var (name, value) in SimConfig)
            if (SimConfigProperties.TryGetValue(name, out var p) && TryConvert(p.PropertyType, value, out object? v))
                p.SetValue(cfg, v);
        if (!Native)
        {
            cfg.CThermal = false; cfg.CLoose = false; cfg.CGas = false; cfg.CContacts = false;
            cfg.CSolve = false; cfg.CHealth = false; cfg.CDust = false;
        }
    }

    static bool TryConvert(Type t, string s, out object? value)
    {
        value = null;
        var inv = CultureInfo.InvariantCulture;
        if (t == typeof(string)) { value = s; return true; }
        if (t == typeof(bool)) { if (bool.TryParse(s?.Trim(), out bool b)) { value = b; return true; } return false; }
        if (t == typeof(int)) { if (int.TryParse(s, NumberStyles.Integer, inv, out int i)) { value = i; return true; } return false; }
        if (t == typeof(float)) { if (float.TryParse(s, NumberStyles.Float, inv, out float f) && float.IsFinite(f)) { value = f; return true; } return false; }
        if (t == typeof(double)) { if (double.TryParse(s, NumberStyles.Float, inv, out double d) && double.IsFinite(d)) { value = d; return true; } return false; }
        return false;
    }

    static bool Double(string s, double min, double max, Action<double> set)
    {
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v) || v < min || v > max)
            return false;
        set(v);
        return true;
    }

    static bool Int(string s, int min, int max, Action<int> set)
    {
        if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) || v < min || v > max)
            return false;
        set(v);
        return true;
    }

    static bool Bool(string s, Action<bool> set)
    {
        if (!bool.TryParse(s?.Trim(), out bool v))
            return false;
        set(v);
        return true;
    }

    static bool Text(string s, Action<string> set)
    {
        if (string.IsNullOrWhiteSpace(s))
            return false;
        set(s.Trim());
        return true;
    }

    public override string ToString()
    {
        string cell = CellM > 0 ? CellM.ToString("R", CultureInfo.InvariantCulture) : "auto";
        string text = FormattableString.Invariant(
            $"threads={Threads} cellM={cell} maxCells={MaxCells} maxEventSimS={MaxEventSimS} maxBeamPulseS={MaxBeamPulseS} settleS={SettleS} blastWatchS={BlastWatchS} stepS={StepS} maxWallS={MaxWallS} reportArmor={(ReportArmor is bool r ? (r ? "true" : "false") : "auto")} native={Native}");
        return SimConfig.Count > 0 ? text + " simConfig={" + string.Join(",", SimConfig) + "}" : text;
    }
}
