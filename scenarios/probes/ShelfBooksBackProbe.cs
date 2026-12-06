using System;
using Sims3.Gameplay;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Interfaces;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER: undoes ShelfBooksProbe.cs. Pablo's general book (the save's ...794592) goes back into his inventory from
    // wherever the reading left it: the home shelf, another inventory, or the world. A book a Sim still holds is not
    // moved: cancel the reading first (scenarios/probes/CancelAllProbe.cs) and give the put-away time to finish.
    public class ShelfBooksBackProbe
    {
        private const ulong BookId = 18031287978496794592uL;

        public static string Run()
        {
            try
            {
                GameObject book = new ObjectGuid(BookId).ObjectFromId<GameObject>();
                Sim pablo = SimNamed("Pablo");
                if (book == null || pablo == null || book.ItemComp == null)
                {
                    return "err=missing;book=" + (book != null) + ";pablo=" + (pablo != null);
                }

                Inventory parent = book.ItemComp.InventoryParent;
                if (parent == pablo.Inventory)
                {
                    return "ok=true;already=pablo";
                }

                string from;
                if (parent != null)
                {
                    from = parent.Owner.GetType().Name;
                    if (!parent.TryToRemove(book, false))
                    {
                        return "err=in use;from=" + from;
                    }
                }
                else if (book.Parent != null)
                {
                    return "err=held;by=" + book.Parent.GetType().Name;
                }
                else
                {
                    from = "world";
                }

                if (!pablo.Inventory.TryToAdd(book))
                {
                    if (parent != null)
                    {
                        parent.TryToAdd(book);
                    }

                    return "err=Pablo refused;from=" + from;
                }

                return "ok=true;from=" + from + ";pablo=" + pablo.Inventory.FindAll<IGameObject>(false).Count;
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }

        private static Sim SimNamed(string first)
        {
            foreach (Sim sim in Sims3.Gameplay.Queries.GetObjects<Sim>())
            {
                if (sim.FirstName == first)
                {
                    return sim;
                }
            }

            return null;
        }
    }
}
