namespace FsCopilot.Tests;

using System.Reflection;
using FsCopilot.Simulation;

// Build 42: the 30-second check carries ages, guards are checked, whoever changed a value last wins.
public class CheckTests
{
    private static readonly Type C = typeof(Coordinator);
    private static Type Nested(string n) => C.GetNestedType(n, BindingFlags.NonPublic)!;
    private static object Update(string name, object v) => Activator.CreateInstance(Nested("Update"), name, v)!;

    private static byte[] Enc(object codec, object packet)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
            codec.GetType().GetMethod("Encode")!.Invoke(codec, [packet, bw]);
        return ms.ToArray();
    }
    private static object Dec(object codec, byte[] b)
    {
        using var br = new BinaryReader(new MemoryStream(b));
        return codec.GetType().GetMethod("Decode")!.Invoke(codec, [br])!;
    }

    private static bool Checkable(string set, bool repair = false) =>
        (bool)C.GetMethod("Checkable", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [new Definition(true, "B:AIRLINER_X", set, null, repair)])!;

    [Fact]
    public void A_check_round_trips_with_its_ages()
    {
        var t = Nested("StateCheck");
        var items = Array.CreateInstance(Nested("Update"), 2);
        items.SetValue(Update("L:A", 1.0), 0);
        items.SetValue(Update("L:B", 0.0), 1);
        var check = Activator.CreateInstance(t, items, new[] { 12, -1 })!;
        var codec = Activator.CreateInstance(t.GetNestedType("Codec")!)!;
        var back = Dec(codec, Enc(codec, check));
        Assert.Equal(new[] { 12, -1 }, (int[])t.GetProperty("Ages")!.GetValue(back)!);
        Assert.Equal(2, ((Array)t.GetProperty("Items")!.GetValue(back)!).Length);
    }

    [Fact]
    public void A_check_without_ages_still_reads()
    {
        var snap = Nested("Snapshot");
        var items = Array.CreateInstance(Nested("Update"), 1);
        items.SetValue(Update("L:A", 1.0), 0);
        var old = Enc(Activator.CreateInstance(snap.GetNestedType("Codec")!)!, Activator.CreateInstance(snap, items)!);
        var t = Nested("StateCheck");
        var back = Dec(Activator.CreateInstance(t.GetNestedType("Codec")!)!, old);
        Assert.Null(t.GetProperty("Ages")!.GetValue(back));
        Assert.Single((Array)t.GetProperty("Items")!.GetValue(back)!);
    }

    [Fact]
    public void A_take_round_trips()
    {
        var t = Nested("CheckTake");
        var codec = Activator.CreateInstance(t.GetNestedType("Codec")!)!;
        var back = Dec(codec, Enc(codec, Activator.CreateInstance(t, Update("B:AIRLINER_FCTL_PRIM1_COVER", 1.0))!));
        Assert.Contains("PRIM1_COVER", back.ToString());
    }

    [Theory]
    [InlineData("value == 0 ? '0 (>B:AIRLINER_FCTL_PRIM1_COVER_Set)' : '1 (>B:AIRLINER_FCTL_PRIM1_COVER_Set)'", true)]   // guard
    [InlineData(null, true)]                                                                                         // plain value
    [InlineData("value == 1 ? '1 (>L:INI_ISIS1_MODE)' : ''", false)]                                                 // press
    [InlineData("value == 1 ? '1 (>B:AIRLINER_PED_ECP_TICK_LEFT_Push)' : '1 (>B:AIRLINER_PED_ECP_TICK_LEFT_Release)'", false)]
    [InlineData("value == 1 ? '1 (>B:X_Inc)' : '1 (>B:X_Dec)'", false)]
    public void Guards_are_checked_presses_are_not(string? set, bool checkable) => Assert.Equal(checkable, Checkable(set!));

    [Fact]
    public void A_press_with_repair_is_still_checked() => Assert.True(Checkable("value == 1 ? '1 (>L:X)' : ''", repair: true));

    [Theory]
    [InlineData("inibuilds-a380.yaml")]
    [InlineData("A350.yaml")]
    public void The_profiles_load_with_pic(string file)
    {
        // relative to the Definitions folder copied next to the tests, as the app loads them
        Assert.True(Definitions.TryLoadTree(file, out var node));
        Assert.NotNull(node);
    }
}
