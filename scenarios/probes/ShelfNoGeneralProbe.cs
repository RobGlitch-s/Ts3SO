using System;
using System.Text;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Interfaces;
using Sims3.Gameplay.Objects;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER or CLIENT, read-only (scenario two-shelf-read): ok=true only while the home bookshelf (...539968) holds no
    // general book, the state in which the server refuses Bookshelf_ReadSomething (its test is only
    // Inventory.Find<BookGeneral>() != null). Run on the server it shows Jennifer took the book; run on a client it shows
    // the Iv mirror carried the shelf's set there.
    public class ShelfNoGeneralProbe
    {
        private const ulong ShelfId = 7787005372684539968uL;

        public static string Run()
        {
            try
            {
                GameObject shelf = new ObjectGuid(ShelfId).ObjectFromId<GameObject>();
                if (shelf == null || shelf.Inventory == null)
                {
                    return "err=no shelf";
                }

                int general = 0;
                StringBuilder items = new StringBuilder();
                foreach (IGameObject item in shelf.Inventory.FindAll<IGameObject>(false))
                {
                    if (item is BookGeneral)
                    {
                        general++;
                    }

                    items.Append(item.GetType().Name).Append(':').Append(item.ObjectId.Value % 100000uL).Append(',');
                }

                return "ok=" + (general == 0 ? "true" : "false") + ";general=" + general + ";items=" + items;
            }
            catch (Exception ex)
            {
                return "err=" + ex.GetType().Name + ";msg=" + ex.Message;
            }
        }
    }
}
