using System;
using Sims3.Gameplay.Tutorial;

namespace SimsOnline.Scratch
{
    // SERVER or CLIENT, changes the game (scenario two-paper-delivery, ): IntroTutorial.TriggerPaperboy makes
    // NewspaperDelivery.NeedsAssignment true for the next lot it checks, the active household's home lot first
    // (Service.FindAssignment), whatever the hour or the day's delivery. The game's own paperboy then comes and delivers
    // a paper (PaperBoySituation, DeliverNewspaper's GlobalFunctions.CreateObject("Newspaper")). On a client before the
    // world-services slice, its own NewspaperDelivery delivers its own paper; with the slice, a presenter client runs no
    // service, so the flag stays set there and nothing comes.
    public class PaperboyTriggerProbe
    {
        public static string Run()
        {
            try
            {
                bool before = IntroTutorial.TriggerPaperboy;
                IntroTutorial.TriggerPaperboy = true;
                return "ok=true;wasSet=" + before;
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
