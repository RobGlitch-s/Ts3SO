using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private sealed class PoseRoute
    {
        internal ulong Owner = 100;
        internal string? Pose = "Ob|100|SetTransform:m|first";
        internal bool Active = true;
        internal bool Present = true;
        internal bool Broken;
    }

    private static bool ReadPoseRoute(object source, out ulong owner, out string pose, out bool active)
    {
        PoseRoute route = (PoseRoute)source;
        if (route.Broken) throw new InvalidOperationException("disposed native route");
        owner = route.Owner; pose = route.Pose!; active = route.Active;
        return route.Present;
    }

    [Test("RoutedObjectPoseCapture.MotionChangesAndFinalPose")]
    private static void RoutedObjectPoseCaptureMotion()
    {
        List<string> lines = new();
        RoutedObjectPoseCapture capture = new(4, ReadPoseRoute, line => { lines.Add(line); return true; });
        PoseRoute route = new();
        Assert(capture.Watch(route) && capture.Watch(route) && capture.Count == 1, "A route starts only one watcher.");
        capture.Tick(); capture.Tick();
        route.Pose = "Ob|100|SetTransform:m|moving"; capture.Tick();
        route.Active = false; route.Pose = "Ob|100|SetTransform:m|last"; capture.Tick();
        Assert(lines.SequenceEqual(new[] { "Ob|100|SetTransform:m|first", "Ob|100|SetTransform:m|moving", "Ob|100|SetTransform:m|last" })
            && capture.Count == 0 && capture.Emitted == 3,
            "Native movement without managed setter calls is captured exactly, including its final inactive pose.");
    }

    [Test("RoutedObjectPoseCapture.MutableOwnerAndDispose")]
    private static void RoutedObjectPoseCaptureMutableOwner()
    {
        List<string> lines = new();
        RoutedObjectPoseCapture capture = new(4, ReadPoseRoute, line => { lines.Add(line); return true; });
        PoseRoute route = new();
        capture.Watch(route); capture.Tick();
        route.Pose = "Ob|100|SetTransform:m|before-follower-change";
        capture.Finish(route);
        route.Owner = 200; route.Pose = "Ob|200|SetTransform:m|vehicle";
        capture.Watch(route); capture.Tick();
        route.Pose = "Ob|200|SetTransform:m|before-dispose"; capture.Finish(route); capture.Tick();
        Assert(lines.Count == 4 && lines[1].Contains("before-follower-change") && lines[2].Contains("|200|")
            && lines[3].Contains("before-dispose") && capture.Count == 0,
            "Subpath follower changes and Dispose preserve the old owner's final pose and track the new native owner.");
    }

    [Test("RoutedObjectPoseCapture.BoundedFailuresAndFreshLifetime")]
    private static void RoutedObjectPoseCaptureBounded()
    {
        List<string> lines = new();
        RoutedObjectPoseCapture capture = new(2, ReadPoseRoute, line => { lines.Add(line); return true; });
        PoseRoute first = new(), second = new() { Owner = 200 }, overflow = new() { Owner = 300 };
        capture.Watch(first); capture.Watch(second);
        Assert(!capture.Watch(overflow) && capture.Overflow == 1, "The route watcher has an explicit bounded overflow counter.");
        first.Broken = true; second.Present = false; capture.Tick();
        Assert(capture.Count == 0 && capture.Errors == 1 && lines.Count == 0, "Invalid or disposed routes retire without emitting fabricated poses.");
        first.Broken = false; capture.Watch(first); capture.Tick(); capture.Clear(); capture.Watch(first); capture.Tick();
        Assert(lines.Count == 2, "A new world or lifetime emits its first pose even at an identical position.");
    }

    [Test("RoutedObjectPoseCapture.MissingPoseAndWriterRetry")]
    private static void RoutedObjectPoseCaptureRetry()
    {
        List<string> lines = new(); bool accepted = false;
        RoutedObjectPoseCapture capture = new(2, ReadPoseRoute, line => { if (!accepted) return false; lines.Add(line); return true; });
        PoseRoute route = new() { Pose = null };
        capture.Watch(route); capture.Tick();
        Assert(capture.Count == 1 && capture.Emitted == 0, "A slotted/temporarily unavailable pose does not invent an absolute placement.");
        route.Pose = "Ob|100|SetTransform:m|final"; route.Active = false; capture.Tick();
        Assert(capture.Count == 1 && capture.Emitted == 0, "A failed emission must not commit its dedup watermark or discard the final pose.");
        accepted = true; capture.Tick();
        Assert(capture.Count == 0 && lines.Count == 1 && capture.Emitted == 1, "The final native pose retries and retires after successful recording.");
    }

    [Test("RoutedObjectPoseCapture.DisposeRetriesFrozenFinalWithoutNativeRead")]
    private static void RoutedObjectPoseCaptureDisposeRetry()
    {
        List<string> lines = new(); bool accepted = false;
        RoutedObjectPoseCapture capture = new(2, ReadPoseRoute, line => { if (!accepted) return false; lines.Add(line); return true; });
        PoseRoute route = new() { Pose = "Ob|100|SetTransform:m|before-native-destroy" };
        capture.Watch(route); capture.Finish(route);
        route.Broken = true; // The native handle is already gone when recording becomes available.
        PoseRoute next = new() { Pose = "Ob|100|SetTransform:m|next-route" };
        capture.Watch(next);
        accepted = true; capture.Tick();
        Assert(capture.Count == 1 && capture.Errors == 0 && lines.Count == 2 && lines[0].Contains("before-native-destroy") && lines[1].Contains("next-route"),
            "Dispose/follower changes retain a bounded immutable final pose after a rejected write, without rereading a destroyed native handle.");
    }

    [Test("RoutedObjectPoseCapture.RejectedFinalCannotBeOvertakenBySameOwner")]
    private static void RoutedObjectPoseCaptureFinalOrder()
    {
        List<string> lines = new(); bool rejectOld = true;
        RoutedObjectPoseCapture capture = new(4, ReadPoseRoute, line => {
            if (rejectOld && line.EndsWith("old-final")) return false;
            lines.Add(line); return true;
        });
        PoseRoute old = new() { Pose = "Ob|100|SetTransform:m|old-final" };
        PoseRoute next = new() { Pose = "Ob|100|SetTransform:m|new-final" };
        PoseRoute unrelated = new() { Owner = 200, Pose = "Ob|200|SetTransform:m|other" };
        capture.Watch(old); capture.Finish(old);
        capture.Watch(next); capture.Tick(); capture.Finish(next);
        capture.Watch(unrelated); capture.Tick();
        Assert(lines.SequenceEqual(new[] { unrelated.Pose }), "Both immediate Finish and normal Tick keep same-owner order while unrelated objects continue.");
        old.Broken = true; next.Broken = true;
        rejectOld = false; capture.Tick();
        Assert(lines.SequenceEqual(new[] { unrelated.Pose, old.Pose, next.Pose }) && capture.Count == 1,
            "Selective writer failures cannot publish a stale old final after a newer pose for that owner.");
    }
}
