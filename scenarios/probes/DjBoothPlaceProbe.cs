using System;
using System.Collections.Generic;
using Sims3.Gameplay;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Objects.PerformanceObjects;
using Sims3.SimIFace;
using Sims3.SimIFace.BuildBuy;

namespace SimsOnline.Scratch
{
    // SERVER, changes the game (scenario dj-booth, docs/engine/seam-gaps-2026-10-25.md row 3): a DJ booth near Jennifer,
    // so she can play it and the server's sound array (DJTurntable's music) is recorded. Reuses a booth within 10 m;
    // otherwise takes the first buy-catalog product whose object is a DJTurntable (the catalog walk the Sims3-MCP mod's
    // buy_object uses: UserToolUtils.GetObjectProductListFiltered), creates it out of the world and places it with the
    // game's own FindGoodLocationNearby, free. var_dj is its id, for the scenario's id:{dj}.
    public class DjBoothPlaceProbe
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

                foreach (DJTurntable near in Sims3.Gameplay.Queries.GetObjects<DJTurntable>(jennifer.Position, 10f))
                {
                    // A booth saved mid-set loads still on with its last DJ as owner, and DoPlay's test refuses every genre
                    // while it plays or has an owner (DJTurntable.cs DoPlay.Definition.Test; dj-booth BLOCKED on the first
                    // run after a boot, 2026-10-31). The scenario's reset has emptied every queue, so no one is playing it:
                    // stop it the game's own way and clear the owner.
                    int cleared = 0;
                    if (near.DJOwnerSim != null || near.IsPlayingMusic())
                    {
                        near.StopMusic();
                        near.TurnOff();
                        near.DJOwnerSim = null;
                        cleared = 1;
                    }

                    return "ok=true;reused=1;cleared=" + cleared + ";var_dj=" + near.ObjectId.Value;
                }

                string tried = "";
                foreach (object o in UserToolUtils.GetObjectProductListFiltered(3221225471u, 4026531839u, ulong.MaxValue,
                    ulong.MaxValue, ulong.MaxValue, 0, uint.MaxValue, 0, 0))
                {
                    BuildBuyProduct p = o as BuildBuyProduct;
                    string name = p == null ? "" : ((p.ObjectInstanceName ?? "") + " " + (p.CatalogName ?? "")).ToLower();
                    if (p == null || (name.IndexOf("dj") < 0 && name.IndexOf("turntable") < 0))
                    {
                        continue;
                    }

                    GameObject go = GlobalFunctions.CreateObjectOutOfWorld(p.ProductResourceKey) as GameObject;
                    if (!(go is DJTurntable))
                    {
                        tried += (p.ObjectInstanceName ?? "?") + ",";
                        if (go != null)
                        {
                            go.Destroy();
                        }

                        continue;
                    }

                    Vector3 pos = jennifer.Position + jennifer.ForwardVector * 2f;
                    Vector3 fwd = -jennifer.ForwardVector;
                    if (!GlobalFunctions.FindGoodLocationNearby(go, ref pos, ref fwd))
                    {
                        go.Destroy();
                        return "err=no room near Jennifer for " + p.ObjectInstanceName;
                    }

                    go.SetPosition(pos);
                    go.SetForward(fwd);
                    go.AddToWorld();
                    return "ok=true;reused=0;product=" + p.ObjectInstanceName + ";var_dj=" + go.ObjectId.Value;
                }

                return "err=no DJTurntable product in the catalog (tried " + tried + ")";
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
