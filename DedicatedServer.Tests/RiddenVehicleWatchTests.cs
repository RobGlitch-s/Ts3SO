namespace SimsOnline.DedicatedServer.Tests;

// (2026-12-06): park-walk's 1.7-5.9 m jumps on a passenger had no writer in the motion folder, because the
// IObjects/ISlots recorders note a write only on the watched object itself and the car is not watched. A write on the
// vehicle a watched Sim rides in is now noted on the rider ("ridden <vehicle> ..."), naming the car's writer.
internal static partial class Program
{
    [Test("MotionWatch.AWriteOnTheRiddenVehicleIsNotedOnTheRider")]
    private static void MotionWatchAWriteOnTheRiddenVehicleIsNotedOnTheRider()
    {
        string root = SolutionRoot();
        string watch = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "MotionWatch.cs"));
        string playout = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "TransformPlayout.cs"));

        int watched = watch.IndexOf("if (sWatched.ContainsKey(obj))", StringComparison.Ordinal);
        int riders = watch.IndexOf("VehiclePlayoutBridge.RidersOf(obj)", StringComparison.Ordinal);
        Assert(watched > 0 && riders > watched, "a watched object is noted as before; only an unwatched one asks for riders");
        Assert(watch.IndexOf("\"ridden \"", riders, StringComparison.Ordinal) > riders
            && watch.IndexOf("sWatched.ContainsKey(riders[i])", riders, StringComparison.Ordinal) > riders,
            "each watched rider gets a ridden line naming the vehicle and its writer");

        Assert(playout.Contains("internal static ulong[] RidersOf(ulong localVehicle)", StringComparison.Ordinal)
            && playout.Contains("return TransformPlayout.RidersOf(localVehicle);", StringComparison.Ordinal),
            "the riders come from the rider map NoteRiderVehicle keeps, through the bridge");
        int body = playout.IndexOf("internal static ulong[] RidersOf(ulong localVehicle)", StringComparison.Ordinal);
        int end = playout.IndexOf("internal static bool IsRiderActive(ulong localSim)", body, StringComparison.Ordinal);
        string ridersOf = playout.Substring(body, end - body);
        Assert(!ridersOf.Contains("sRiderVehicle[", StringComparison.Ordinal) && !ridersOf.Contains(".Remove(", StringComparison.Ordinal)
            && !ridersOf.Contains(".Clear(", StringComparison.Ordinal), "reading the riders changes nothing");
    }

    // (2026-12-06): after a late join the phone in Jennifer's hand read hidden 2 on the server, 3 on client 1 and
    // 0 on client 2 (20261206-055605), with no write on record. A hidden-flags write on a prop whose slot parent is a
    // watched Sim is noted on that Sim ("held <prop> ..."), on the server and on each client.
    [Test("MotionWatch.AHiddenFlagsWriteOnAHeldPropIsNotedOnItsHolder")]
    private static void MotionWatchAHiddenFlagsWriteOnAHeldPropIsNotedOnItsHolder()
    {
        string watch = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "MotionWatch.cs"));
        int watched = watch.IndexOf("if (sWatched.ContainsKey(obj))", StringComparison.Ordinal);
        int held = watch.IndexOf("call.StartsWith(\"ObjectSetHiddenFlags\", StringComparison.Ordinal)", StringComparison.Ordinal);
        Assert(watched > 0 && held > watched, "only a hidden-flags write on an unwatched object asks for its holder");
        Assert(watch.IndexOf("Slots.GetParentId(new ObjectGuid(obj))", held, StringComparison.Ordinal) > held
            && watch.IndexOf("sWatched.ContainsKey(parent.Value)", held, StringComparison.Ordinal) > held
            && watch.IndexOf("\"held \"", held, StringComparison.Ordinal) > held, "noted on the watched slot parent, naming the prop");
    }
}
