using System;
using System.Collections.Generic;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Objects.PerformanceObjects;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario dj-booth, after its checks): every DJ booth within 10 m of Jennifer stopped and
    // removed, so the booth DjBoothPlaceProbe placed does not stay on the home lot. The server saves its live world under
    // the boot save at every client join (HeadlessSims3Host's SAVE_GAME for a joining client), so a booth left behind is
    // in the next boot's world, plays from load and pulls the Sims into crowd interactions (sleep-bed BLOCKED behind
    // DJTurntable+BooDJ, 2026-10-31). The DJ's queue is cancelled first; then the game's own StopMusic, TurnOff and Destroy.
    public class DjBoothRemoveProbe
    {
        public static string Run()
        {
            try
            {
                Sim jennifer = null;
                foreach (Sim s in Sims3.Gameplay.Queries.GetObjects<Sim>())
                {
                    if (s.FirstName == "Jennifer")
                    {
                        jennifer = s;
                        break;
                    }
                }

                if (jennifer == null)
                {
                    return "err=no Jennifer";
                }

                List<DJTurntable> booths = new List<DJTurntable>(Sims3.Gameplay.Queries.GetObjects<DJTurntable>(jennifer.Position, 10f));
                int removed = 0;
                foreach (DJTurntable booth in booths)
                {
                    Sim dj = booth.DJOwnerSim;
                    if (dj != null && dj.InteractionQueue != null)
                    {
                        dj.InteractionQueue.CancelAllInteractions();
                    }

                    booth.StopMusic();
                    booth.TurnOff();
                    booth.DJOwnerSim = null;
                    booth.Destroy();
                    removed++;
                }

                return "ok=true;removed=" + removed;
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
