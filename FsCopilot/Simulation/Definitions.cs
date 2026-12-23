using Avalonia.Platform;

namespace FsCopilot.Simulation;

using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Connection;
using Jint;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

public class Definitions : IReadOnlyCollection<Definition>
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithObjectFactory(type =>
        {
            if (type == typeof(Config)) return new Config();
            if (type == typeof(Config.Link)) return new Config.Link();
            return Activator.CreateInstance(type)!;
        })
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        // .IgnoreUnmatchedProperties()
        .Build();

    private static readonly Regex UpdatedRx =
        new(@"^\s*#\s*Updated:\s*(?<date>.+?)\s*$",
            RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private readonly Definition[] _links;


    public string Name { get; }
    public DateTime UpdatedAt { get; }
    public string[] Ignore { get; }
    public string[] Pointer { get; }
    public string[] Notes { get; }

    private Definitions(string name, DateTime updatedAt, Definition[] links, string[] ignore, string[] pointer, string[] notes)
    {
        Name = name;
        UpdatedAt = updatedAt;
        _links = links;
        Ignore = ignore;
        Pointer = pointer;
        Notes = notes;
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicConstructors, typeof(Config))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicConstructors, typeof(Config.Link))]
    private static Config? ParseConfig(string yaml) => Deserializer.Deserialize<Config?>(yaml);

    public static bool TryLoadTree(string path, out DefinitionNode node)
    {
        Config? cfg;
        try
        {
            var cfgFile = File.ReadAllText(Path.Combine([AppContext.BaseDirectory, "Definitions", ..path.Split('/')])).Trim();
            if (string.IsNullOrWhiteSpace(cfgFile))
            {
                node = DefinitionNode.Empty;
                return true;
            }
            cfg = ParseConfig(cfgFile);
            if (cfg == null)
            {
                node = DefinitionNode.Empty;
                return false;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Log.Information("[Definitions] Failed to load {Module} configuration", path);
            node = DefinitionNode.Empty;
            return false;
        }
        catch (Exception e)
        {
            Log.Error(e, "[Definitions] Failed to load {Module} configuration", path);
            node = DefinitionNode.Empty;
            return false;
        }

        var master = (cfg.Master ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m.Get))
            .Select(m => new Definition(false, m.Get, m.Set, m.Skp, m.Repair) { Session = m.Session, Fix = Inputs(m.Fix), Pic = m.Pic }).ToArray();
        var shared = (cfg.Shared ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m.Get))
            .Select(m => new Definition(true, m.Get, m.Set, m.Skp, m.Repair) { Follow = m.Follow, Steps = m.Steps, When = m.When, Session = m.Session, Fix = Inputs(m.Fix), Pic = m.Pic }).ToArray();
        var ignore = (cfg.Ignore ?? []).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).ToArray();
        var pointer = (cfg.Pointer ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToArray();
        var notes = (cfg.Notes ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToArray();
        node = new(path, (cfg.Include ?? [])
            .Select(i =>
            {
                var loaded = TryLoadTree(i, out var child);
                return (loaded, child);
            })
            .Where(def => def.loaded)
            .Select(def => def.child)
            .ToArray(), master, shared, ignore, pointer, notes);
        return true;
    }

    public static Definitions Load(string name)
    {
        var cfgFile = LoadModule($"{name}.yaml") ?? string.Empty;
        if (!TryLoadTree($"{name}.yaml", out var node)) return new(name, DateTime.MinValue, [], [], [], []);
        var master = new List<Definition>();
        var shared = new List<Definition>();
        var ignore = new List<string>();
        var pointer = new List<string>();
        var notes = new List<string>();
        Collect(node, master, shared, ignore, pointer, notes);
        var simVars = master.Concat(shared).ToArray();
        return new(name, TryReadUpdatedUtc(cfgFile) ?? DateTime.MinValue, simVars, ignore.ToArray(), pointer.ToArray(), notes.ToArray());
    }

    private static string? LoadModule(string path)
    {
        try
        {
            return File.ReadAllText(Path.Combine([AppContext.BaseDirectory, "Definitions", ..path.Split('/')])).Trim();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Log.Information("[Definitions] Failed to load {Module} configuration", path);
            return null;
        }
        catch (Exception e)
        {
            Log.Error(e, "[Definitions] Failed to load {Module} configuration", path);
            return null;
        }
    }

    private static void Collect(DefinitionNode node, List<Definition> master, List<Definition> shared, List<string> ignore,
        List<string> pointer, List<string> notes)
    {
        notes.AddRange(node.Notes);
        foreach (var child in node.Include) Collect(child, master, shared, ignore, pointer, notes);
        master.AddRange(node.Master);
        shared.AddRange(node.Shared);
        ignore.AddRange(node.Ignore);
        pointer.AddRange(node.Pointer);
    }

    private static DateTime? TryReadUpdatedUtc(string cfgFile)
    {
        var m = UpdatedRx.Match(cfgFile);
        if (!m.Success) return null;

        var raw = m.Groups["date"].Value.Trim();

        // ISO format
        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            return dt;

        // yyyy-MM-dd HH:mm:ss format
        if (DateTime.TryParseExact(raw, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dt))
            return dt;

        return null;
    }

    public static Definitions Save(string name, byte[] file)
    {
        try
        {
            var definitionsPath = Path.Combine([AppContext.BaseDirectory, "Definitions"]);
            if (!Directory.Exists(definitionsPath))
                Directory.CreateDirectory(definitionsPath);
            File.WriteAllBytes(Path.Combine([AppContext.BaseDirectory, "Definitions", $"{name}.yaml"]), file);
        }
        catch (Exception e)
        {
            Log.Error(e, "[Definitions] Failed to save {Module} configuration", name);
        }
        return Load(name);
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties
                                | DynamicallyAccessedMemberTypes.NonPublicConstructors)]
    private class Config
    {
        [YamlMember(Alias = "include")]
        public string[]? Include { get; set; } = [];
        [YamlMember(Alias = "shared")]
        public Link[]? Shared { get; set; } = [];
        [YamlMember(Alias = "master")]
        public Link[]? Master { get; set; } = [];
        [YamlMember(Alias = "ignore")]
        public string[]? Ignore { get; set; } = [];
        // An instrument identifier takes every panel carrying it; add the url query
        // (e.g. 'DisplayUnits|config=Default') to name one panel of several.
        [YamlMember(Alias = "pointer")]
        public string[]? Pointer { get; set; } = [];
        [YamlMember(Alias = "notes")]
        public string[]? Notes { get; set; } = [];

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
        public class Link
        {
            [YamlMember(Alias = "get")]
            public string Get { get; set; } = string.Empty;
            [YamlMember(Alias = "set")]
            public string? Set { get; set; }
            [YamlMember(Alias = "skp")]
            public string? Skp { get; set; }
            // Not synced live: only compared when a pilot joins and at the 30-second check, where a
            // difference runs set: once (an engaged autopilot, read from its light, pressed on the other PC).
            [YamlMember(Alias = "repair")]
            public bool Repair { get; set; }
            // Synced, but the other pilot's value is applied only once clicks have settled and this
            // pilot has not just changed it (a screen page: a click still on its way must not land on
            // a page it was not meant for).
            [YamlMember(Alias = "follow")]
            public bool Follow { get; set; }
            // Repair of a knob moved by presses: how much one press moves it. The repair presses
            // (one a second) until the value matches, instead of once.
            [YamlMember(Alias = "steps")]
            public double Steps { get; set; }
            // Repair only while the pilot in control has this other value, as "NAME = VALUE"
            // (a page picked by hand: its light is on).
            [YamlMember(Alias = "when")]
            public string? When { get; set; }
            // Synced for the session only: this PC's value is kept before the other pilot's is applied
            // and put back when the session ends (an aircraft option from the host's EFB).
            [YamlMember(Alias = "session")]
            public bool Session { get; set; }
            // With repair: a result the aircraft computes (an engine running, the APU, a pack). It is
            // never written: when it stays different from the pilot in control's, these inputs are
            // applied again with the pilot in control's values.
            [YamlMember(Alias = "fix")]
            public string[]? Fix { get; set; }
            // At the 30-second check the pilot in control's value wins, not whoever changed it last:
            // the aircraft changes it by itself too (an autopilot that disconnects).
            [YamlMember(Alias = "pic")]
            public bool Pic { get; set; }
        }
    }

    // "L:NAME, Units" -> "L:NAME", the key the links are kept under.
    private static string[] Inputs(string[]? fix) =>
        fix?.Select(f => f.Split(',')[0].Trim()).Where(f => f.Length > 0).ToArray() ?? [];

    public IEnumerator<Definition> GetEnumerator() => _links.AsReadOnly().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public int Count => _links.Length;
}

public record DefinitionNode(
    string Path,
    DefinitionNode[] Include,
    Definition[] Master,
    Definition[] Shared,
    string[] Ignore,
    string[] Pointer,
    string[] Notes)
{
    public static readonly DefinitionNode Empty = new(string.Empty, [], [], [], [], [], []);
}

public partial class Definition
{
    [GeneratedRegex(@"^(?<args>.*?)\s*\(\>\s*(?<name>[^,\)]+)\s*(?:,\s*(?<units>[^\)]+))?\s*\)$", RegexOptions.CultureInvariant)]
    private static partial Regex SetRegex();
    
    private readonly string? _set;
    /// <summary>The set: text as written in the profile.</summary>
    public string? SetText => _set;
    public bool Shared { get; init; }
    public string Get { get; init; }
    public string Units { get; init; }
    public string? Skip { get; init; }
    public bool Repair { get; init; }
    public bool Follow { get; init; }
    public double Steps { get; init; }
    public string? When { get; init; }
    public bool Session { get; init; }
    /// <summary>At the check the pilot in control's value wins (the aircraft changes it by itself too).</summary>
    public bool Pic { get; init; }
    /// <summary>A result's inputs, applied again from the pilot in control when the result differs.</summary>
    public string[] Fix { get; init; } = [];

    public Definition(bool shared, string get, string? set, string? skp, bool repair = false)
    {
        Shared = shared;
        Repair = repair;
        var parts = get.Split(',');
        Get = parts[0].Trim();
        Units = parts.Length > 1 
            ? parts[1].Trim() 
            : Get.Length > 0 && (Get[0] == 'K' || Get[0] == 'H')
                ? string.Empty 
                : "Number";
        _set = set?.Trim();
        Skip = skp?.Trim();
    }

    public string Set(object value, object current)
    {
        var valueStr = Convert.ToString(value, CultureInfo.InvariantCulture);
        // current = Math.Round(Convert.ToDouble(current), 15);
        // value = Math.Round(Convert.ToDouble(value), 15);
        // if (_set == null) return $"{Convert.ToDouble(value).ToString("G15", CultureInfo.InvariantCulture)} (>{Get})";
        if (_set == null) return !string.IsNullOrWhiteSpace(Units) ? $"{valueStr} (>{Get}, {Units})" : $"{valueStr} (>{Get})";
        
        // var set = _set;
        if (_set.IndexOfAny(['\'', '`', '?', '{', '}'])  >= 0)
        {
            try
            {
                var engine = new Engine().SetValue("value", value).SetValue("current", current);
                return engine.Evaluate(_set).AsString();
            }
            catch (Exception e)
            {
                Log.Error(e, "[Definitions] Unable to parse event expression {Name}", _set);
                return string.Empty;
            }
        }
        
        if (_set.StartsWith('(')) return $"{valueStr} {_set}";

        return _set;
    }

    public string ParseSet(object value, object current, out string sUnits, out object[] values)
    {
        var exp = Set(value, current);

        var m = SetRegex().Match(exp);
        if (!m.Success)
        {
            sUnits = Units;
            values = [value];
            return Get;
        }

        var set = m.Groups["name"].Value.Trim();
        sUnits = m.Groups["units"].Value.Trim();
        values = m.Groups["args"].Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Select(ParseParam)
            .Reverse()
            .ToArray();
        if (values.Length == 0) values = [value];
        
        if (set.Length > 2 && set[0] == 'K' && set[1] == ':' && set[3] == ':')
            set = $"K:{set[4..]}";
        
        return set;
        
        object ParseParam(string p) => uint.TryParse(p, out var ui)
            ? ui
            : int.TryParse(p, out var i)
                ? i
                : double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    ? d
                    : 0;
    }

    /// Applies an incoming value to the sim. Used for updates received from a peer and for local playback.
    /// Updates from a peer are registered with Skip so the change they cause is not sent straight back out.
    private static bool Same(object value, object? current) => current != null && Simulation.Skip.Same(value, current);

    /// <summary>True for a press-style entry (its set writes only when the value is 1, or similar):
    /// such values are never resent or repaired, or a press would be repeated.</summary>
    public bool Conditional => _set != null && _set.Contains('?');

    public void ApplyTo(SimClient sim, object value, object? current, bool fromPeer)
    {
        if (!Shared)
        {
            var set = ParseSet(value, current ?? value, out var units, out var values);
            if (values.Length == 0) return;
            sim.Set(set, units, values);
        }
        else
        {
            var expression = Set(value, current ?? value);
            if (string.IsNullOrWhiteSpace(expression)) return;
            if (expression.Contains(">K:#"))
            {
                var set = ParseSet(value, current ?? value, out var units, out var values);
                if (values.Length == 0) return;
                if (fromPeer && !Same(value, current)) Simulation.Skip.Next(Get, value);
                sim.Set(set, units, values);
            }
            else
            {
                if ((expression.Contains(">K:") || expression.Contains(">B:"))
                    && expression.Contains("TOGGLE", StringComparison.OrdinalIgnoreCase)
                    && value.Equals(current)) return;
                // Only a change is echoed: the same value again (a resend, the 30-second check) is not.
                if (fromPeer && !Same(value, current)) Simulation.Skip.Next(Get, value);
                sim.Execute(expression);
            }
        }
    }
}
