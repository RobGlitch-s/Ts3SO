using System;
using Sims3.Gameplay.Tutorial;

namespace SimsOnline.Scratch
{
    // CLIENT (scenario two-paper-delivery, ): after PaperboyTriggerProbe set IntroTutorial.TriggerPaperboy, the
    // flag must still be set on a presenter client: only NewspaperDelivery.NeedsAssignment clears it, and that runs from
    // Services.Simulate, which the fork's world-services slice skips there. A cleared flag means this game's services ran
    // (it assigned its own paperboy). The flag is cleared afterwards so a later run starts clean.
    public class PaperboyTriggerHeldProbe
    {
        public static string Run()
        {
            bool held = IntroTutorial.TriggerPaperboy;
            IntroTutorial.TriggerPaperboy = false;
            return (held ? "ok=true" : "ok=false;why=this game's NewspaperDelivery consumed the trigger (its services ran)")
                + ";held=" + held;
        }
    }
}
