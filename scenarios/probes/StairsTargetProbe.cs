using System;
using System.Text;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interfaces;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER, reads only (scenario stairs-sit, W3 stairs): a free seat above the ground floor that Jennifer can walk up
    // to. Her home lot first; else the nearest community lot that has stairs and such a seat (another household's home
    // is left out: a visitor is not let upstairs). Prints var_up (the seat), var_uplot, var_uplevel. When there is
    // none it fails and lists every lot that has stairs with what stands above its ground floor, to pick by hand.
    public class StairsTargetProbe
    {
        private static bool IsSeat(string type, bool chairsOnly)
        {
            if (type.IndexOf("Chair", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return !chairsOnly && (type.IndexOf("Sofa", StringComparison.OrdinalIgnoreCase) >= 0
                || type.IndexOf("Loveseat", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        // How far an object stands above the ground floor at its spot. Its Level does not say: on a lot with a
        // foundation the ground floor is Level 1, 0.75 m up (run 20261205-141505 picked such a chair).
        private const float StoreyMetres = 2.5f; // a storey is 3 m

        private static float Above(GameObject o)
        {
            Vector3 at = o.Position;
            return at.y - World.GetLevelHeight(at.x, at.z, 0);
        }

        // The seat on this lot to walk up to: the lowest floor a storey or more above the ground, a chair before a
        // sofa, then the one nearest the lot's first stairs. Null when the lot has no stairs or no free seat up there.
        private static GameObject Seat(Lot lot, StringBuilder seen)
        {
            IStairs[] stairs = lot.GetObjects<IStairs>();
            if (stairs == null || stairs.Length == 0)
            {
                return null;
            }

            Vector3 foot = stairs[0].Position;
            GameObject best = null;
            bool bestChair = false;
            float bestMetres = 0f;
            int above = 0;
            StringBuilder types = new StringBuilder();
            foreach (GameObject o in lot.GetObjects<GameObject>())
            {
                if (o.Level < 1 || o is Sim || Above(o) < StoreyMetres)
                {
                    continue;
                }

                string type = o.GetType().Name;
                if (above < 12)
                {
                    types.Append(type).Append('@').Append(o.Level).Append(' ');
                }

                above++;
                if (!IsSeat(type, false) || o.InUse)
                {
                    continue;
                }

                bool chair = IsSeat(type, true);
                float metres = (o.Position - foot).Length();
                bool better = best == null || o.Level < best.Level
                    || (o.Level == best.Level && ((chair && !bestChair) || (chair == bestChair && metres < bestMetres)));
                if (better)
                {
                    best = o;
                    bestChair = chair;
                    bestMetres = metres;
                }
            }

            seen.Append("lot ").Append(lot.LotId).Append(lot.IsCommunityLot ? " community" : " home")
                .Append(" stairs ").Append(stairs.Length).Append(" above ").Append(above)
                .Append(best == null ? " no free seat" : " seat").Append(" [").Append(types.ToString().Trim()).Append("], ");
            return best;
        }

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
                    return "ok=false;err=no Jennifer";
                }

                StringBuilder seen = new StringBuilder();
                Lot home = jennifer.Household != null ? jennifer.Household.LotHome : null;
                GameObject seat = home != null ? Seat(home, seen) : null;
                bool atHome = seat != null;
                if (seat == null)
                {
                    float nearest = 0f;
                    foreach (Lot lot in LotManager.AllLots)
                    {
                        if (lot == null || lot == home || lot.IsWorldLot || !lot.IsCommunityLot)
                        {
                            continue;
                        }

                        GameObject found = Seat(lot, seen);
                        if (found == null)
                        {
                            continue;
                        }

                        float metres = (found.Position - jennifer.Position).Length();
                        if (seat == null || metres < nearest)
                        {
                            seat = found;
                            nearest = metres;
                        }
                    }
                }

                if (seat == null)
                {
                    return "ok=false;err=no free seat a storey above the ground on the home lot or a community lot with stairs;seen="
                        + seen;
                }

                return "ok=true;var_up=" + seat.ObjectId.Value + ";var_uplot=" + seat.LotCurrent.LotId
                    + ";var_uplevel=" + seat.Level + ";above=" + Above(seat).ToString("F2") + ";type=" + seat.GetType().Name + ";home=" + atHome
                    + ";at=" + seat.Position.x.ToString("F1") + "," + seat.Position.z.ToString("F1")
                    + ";metres=" + (seat.Position - jennifer.Position).Length().ToString("F0")
                    + ";jenniferLevel=" + jennifer.Level + ";seen=" + seen;
            }
            catch (Exception ex)
            {
                return "ok=false;err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
