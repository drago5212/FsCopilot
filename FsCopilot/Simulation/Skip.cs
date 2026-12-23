using System.Globalization;

namespace FsCopilot.Simulation;

/// <summary>
/// Echo guard: a value applied from the peer comes back from the sim as a local change, and must not be
/// sent straight back out.
///
/// Values from the peer are remembered with the value itself (<see cref="Next(string, object)"/>), and a
/// local change is only taken for an echo when it matches one of them. The sim often reports only the last
/// of several quick values (a knob turned fast, a lever moved), so counting echoes left a count behind that
/// then swallowed this pilot's own next changes for up to two seconds, and the other aircraft kept the old
/// value. Named skips without a value (a profile's skp:) still count, as before.
/// </summary>
public static class Skip
{
    private static readonly TimeSpan ResetAfter = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ValueLife = TimeSpan.FromSeconds(3);

    private sealed class Entry
    {
        public int Count;
        public DateTime LastAdded;
    }

    private sealed record Pending(object Value, DateTime At);

    private static readonly ConcurrentDictionary<string, Entry> Entries = new();
    private static readonly ConcurrentDictionary<string, List<Pending>> Values = new();
    private static readonly ConcurrentDictionary<string, DateTime> Warned = new();

    /// <summary>The sim is expected to report <paramref name="value"/> for <paramref name="name"/> soon.</summary>
    public static void Next(string name, object value)
    {
        var list = Values.GetOrAdd(name, _ => []);
        lock (list)
        {
            list.Add(new(value, DateTime.UtcNow));
            if (list.Count > 64) list.RemoveRange(0, list.Count - 64);
        }
    }

    /// <summary>The next change of <paramref name="name"/>, whatever its value, is an echo.</summary>
    public static void Next(string name)
    {
        var now = DateTime.UtcNow;
        Entries.AddOrUpdate(name,
            _ => new() { Count = 1, LastAdded = now },
            (_, entry) =>
            {
                entry.Count += 1;
                entry.LastAdded = now;
                return entry;
            });
    }

    /// <summary>True when this local value of <paramref name="name"/> is the echo of a peer's value.</summary>
    public static bool Should(string name, object? value)
    {
        if (value != null && Values.TryGetValue(name, out var list))
        {
            var now = DateTime.UtcNow;
            lock (list)
            {
                var expired = list.RemoveAll(p => now - p.At > ValueLife);
                if (expired > 0) Note(name, expired);
                var i = list.FindLastIndex(p => Same(p.Value, value));
                if (i >= 0)
                {
                    // This one and every older value: the sim passed them.
                    list.RemoveRange(0, i + 1);
                    return true;
                }
            }
        }

        return ShouldCount(name);
    }

    private static bool ShouldCount(string name)
    {
        if (!Entries.TryGetValue(name, out var entry)) return false;

        var elapsed = DateTime.UtcNow - entry.LastAdded;
        if (elapsed > ResetAfter)
        {
            Entries.TryRemove(name, out _);
            return false;
        }

        if (entry.Count <= 0) return false;
        if (--entry.Count <= 0) Entries.TryRemove(name, out _);
        return true;
    }

    // The sim did not come back with a value we applied: it rejected it, rounded it, or put its own back
    // (the 30-second check repairs what is left). Logged once a minute per variable at most.
    private static void Note(string name, int count)
    {
        var now = DateTime.UtcNow;
        if (Warned.TryGetValue(name, out var last) && now - last < TimeSpan.FromMinutes(1)) return;
        Warned[name] = now;
        Log.Information("[Skip] {Count} value(s) from the other pilot for {Name} were not echoed by the sim", count, name);
    }

    public static bool Same(object a, object b)
    {
        if (a is string || b is string)
            return Equals(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture));
        try
        {
            var x = Convert.ToDouble(a, CultureInfo.InvariantCulture);
            var y = Convert.ToDouble(b, CultureInfo.InvariantCulture);
            return Math.Abs(x - y) <= 1e-4 + 1e-5 * Math.Abs(x);
        }
        catch (Exception) { return Equals(a, b); }
    }
}
