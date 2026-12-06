using System;
using Sims3.Gameplay;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Interfaces;
using Sims3.SimIFace;

namespace SimsOnline.Scratch
{
    // SERVER: the home bookshelf both Sims' near: picks resolve to
    // (BookshelfCountryMed2x1 ...539968, the only bookshelf on the home lot) holds three skill books and a toddler book.
    // Bookshelf_ReadSomething's test is only Inventory.Find<BookGeneral>() != null, and Bookshelf.ChooseBook picks only
    // general books, so Read Something fails on it everywhere. This moves Pablo's general book (the save's ...794592) from
    // his inventory onto the shelf: Jennifer reading takes it off again (Bookshelf.Read_GetBook, Inventory.TryToRemove),
    // and the server then refuses Read Something on the shelf. The move goes through the engine (TryToRemove without the
    // scene, TryToAdd), so the Iv mirror carries both inventories' new sets to the clients. The save's other bookshelves
    // are on other lots, and Book.CanAddToInventory refuses a book from another lot. ShelfBooksBackProbe.cs undoes it.
    public class ShelfBooksProbe
    {
        private const ulong ShelfId = 7787005372684539968uL;
        private const ulong BookId = 18031287978496794592uL;

        public static string Run()
        {
            try
            {
                GameObject shelf = new ObjectGuid(ShelfId).ObjectFromId<GameObject>();
                GameObject book = new ObjectGuid(BookId).ObjectFromId<GameObject>();
                Sim pablo = SimNamed("Pablo");
                if (shelf == null || book == null || pablo == null || book.ItemComp == null)
                {
                    return "err=missing;shelf=" + (shelf != null) + ";book=" + (book != null) + ";pablo=" + (pablo != null);
                }

                Inventory parent = book.ItemComp.InventoryParent;
                if (parent == shelf.Inventory)
                {
                    return "ok=true;already=shelf;shelf=" + shelf.Inventory.FindAll<IGameObject>(false).Count;
                }

                if (parent != pablo.Inventory)
                {
                    return "err=book not in Pablo's inventory;parent=" + (parent == null ? "none" : parent.Owner.GetType().Name);
                }

                if (!pablo.Inventory.TryToRemove(book, false))
                {
                    return "err=remove refused";
                }

                if (!shelf.Inventory.TryToAdd(book))
                {
                    pablo.Inventory.TryToAdd(book);
                    return "err=shelf refused";
                }

                return "ok=true;general=" + BookId + ";shelf=" + shelf.Inventory.FindAll<IGameObject>(false).Count
                    + ";pablo=" + pablo.Inventory.FindAll<IGameObject>(false).Count;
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
