// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.

using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SimsOnlineServerHost
{
    // part A: an inventory on a client holds what the server's holds. A client's pie menu runs the client's own
    // tests on its own copies, and some tests read an inventory: Bookshelf_ReadSomething.Definition.Test is only
    // target.Inventory.Find<BookGeneral>() != null (Bookshelf_ReadSomething.cs:34-36), so a shelf whose only book the
    // server's Sim had taken out (Bookshelf.Read_GetBook: Inventory.TryToRemove, then the carry) still offered Read on
    // the other player's client. The server sends a watched inventory's whole set when it changes and now and then again:
    //   Iv|owner|item,item,...|Type,Type,...   (ids ascending, each once; "-" = empty; each item's type name, same order)
    // and the client moves its objects in or out of its copy of the owner's inventory (Presentation/Inventories.cs).
    // O descriptions normally establish each item's server-id alias before this line. Types are a fallback for runtime
    // items whose object cannot be described; only a unique server/local type match is safe to pair. A line without
    // types (an older server) pairs nothing. Public: the presentation module, a separate assembly, reads the lines.
    public static class InventorySet
    {
        public const string Kind = "Iv";

        // A larger set (a full fridge) is not sent; that owner's menus keep the client's own state.
        public const int MaxItems = 200;

        // Current complete membership only. An oversized or unreadable set withdraws the previous snapshot;
        // it must not masquerade as the current state when a client joins. No engine types so tests use this cache.
        public sealed class SnapshotCache
        {
            private readonly int mCapacity;
            private readonly Dictionary<ulong, string> mLines = new Dictionary<ulong, string>();

            public SnapshotCache(int capacity)
            {
                mCapacity = capacity;
            }

            public void Record(ulong owner, int itemCount, string line)
            {
                if (itemCount < 0 || itemCount > MaxItems || line == null)
                {
                    Forget(owner);
                    return;
                }

                if (mLines.ContainsKey(owner) || mLines.Count < mCapacity)
                {
                    mLines[owner] = line;
                }
            }

            public void Forget(ulong owner)
            {
                mLines.Remove(owner);
            }

            public List<string> Lines(IEnumerable<ulong> owners, Dictionary<ulong, int> depths)
            {
                List<ulong> ordered = new List<ulong>(owners);
                SortOwnersByDepth(ordered, depths);
                List<string> lines = new List<string>();
                for (int i = 0; i < ordered.Count; i++)
                {
                    string line;
                    if (mLines.TryGetValue(ordered[i], out line))
                    {
                        lines.Add(line);
                    }
                }

                return lines;
            }
        }

        public static string Membership(List<ulong> items)
        {
            if (items == null || items.Count == 0)
            {
                return "-";
            }

            List<ulong> sorted = new List<ulong>(items);
            sorted.Sort();
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < sorted.Count; i++)
            {
                if (i > 0 && sorted[i] == sorted[i - 1])
                {
                    continue;
                }

                if (sb.Length > 0)
                {
                    sb.Append(',');
                }

                sb.Append(sorted[i].ToString(CultureInfo.InvariantCulture));
            }

            return sb.ToString();
        }

        // The membership as above, and each kept item's type in the same order (typeList; "-" when empty). types runs
        // parallel to items; a type name holding ',' or '|' is written with '_' there.
        public static string Membership(List<ulong> items, List<string> types, out string typeList)
        {
            typeList = "-";
            if (items == null || items.Count == 0)
            {
                return "-";
            }

            List<int> order = new List<int>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                order.Add(i);
            }

            order.Sort(delegate(int a, int b) { return items[a] != items[b] ? items[a].CompareTo(items[b]) : a.CompareTo(b); });
            StringBuilder ids = new StringBuilder();
            StringBuilder names = new StringBuilder();
            for (int k = 0; k < order.Count; k++)
            {
                int i = order[k];
                if (k > 0 && items[i] == items[order[k - 1]])
                {
                    continue;
                }

                if (ids.Length > 0)
                {
                    ids.Append(',');
                    names.Append(',');
                }

                ids.Append(items[i].ToString(CultureInfo.InvariantCulture));
                string name = types != null && i < types.Count && !string.IsNullOrEmpty(types[i]) ? types[i] : "?";
                names.Append(name.Replace(',', '_').Replace('|', '_'));
            }

            typeList = names.ToString();
            return ids.ToString();
        }

        public static string Line(ulong owner, string membership)
        {
            return Kind + "|" + owner.ToString(CultureInfo.InvariantCulture) + "|" + membership;
        }

        public static string Line(ulong owner, string membership, string typeList)
        {
            return membership == "-" || string.IsNullOrEmpty(typeList) || typeList == "-"
                ? Line(owner, membership)
                : Line(owner, membership) + "|" + typeList;
        }

        // As Parse, with each item's type (none when the line has no types or their count is not the items').
        public static bool Parse(string[] f, out ulong owner, out List<ulong> items, out List<string> types)
        {
            types = new List<string>();
            if (!Parse(f, out owner, out items))
            {
                return false;
            }

            if (f.Length >= 5 && items.Count > 0)
            {
                string[] names = f[4].Split(',');
                if (names.Length == items.Count)
                {
                    types.AddRange(names);
                }
            }

            return true;
        }

        // Runtime items that could not be described: pair only a type that occurs once on each side. "?" and ambiguous
        // same-type groups remain unmapped rather than assigning a local object an arbitrary server identity.
        public static void Pair(List<ulong> missing, List<string> missingTypes, List<ulong> own, List<string> ownTypes,
            List<ulong> pairedServer, List<ulong> pairedLocal)
        {
            if (missingTypes == null || missingTypes.Count != missing.Count || ownTypes == null || ownTypes.Count != own.Count)
            {
                return;
            }

            Dictionary<string, int> missingCounts = new Dictionary<string, int>();
            Dictionary<string, int> ownCounts = new Dictionary<string, int>();
            for (int i = 0; i < missingTypes.Count; i++)
            {
                if (missingTypes[i] != "?")
                {
                    missingCounts[missingTypes[i]] = missingCounts.ContainsKey(missingTypes[i]) ? missingCounts[missingTypes[i]] + 1 : 1;
                }
            }

            for (int i = 0; i < ownTypes.Count; i++)
            {
                ownCounts[ownTypes[i]] = ownCounts.ContainsKey(ownTypes[i]) ? ownCounts[ownTypes[i]] + 1 : 1;
            }

            bool[] used = new bool[own.Count];
            for (int i = 0; i < missing.Count; i++)
            {
                int missingCount;
                int ownCount;
                if (missingTypes[i] == "?" || !missingCounts.TryGetValue(missingTypes[i], out missingCount)
                    || missingCount != 1 || !ownCounts.TryGetValue(missingTypes[i], out ownCount) || ownCount != 1)
                {
                    continue;
                }

                for (int j = 0; j < own.Count; j++)
                {
                    if (!used[j] && ownTypes[j] == missingTypes[i])
                    {
                        used[j] = true;
                        pairedServer.Add(missing[i]);
                        pairedLocal.Add(own[j]);
                        break;
                    }
                }
            }
        }

        public static void SortOwnersByDepth(List<ulong> owners, Dictionary<ulong, int> depths)
        {
            owners.Sort(delegate(ulong a, ulong b)
            {
                int depthA;
                int depthB;
                if (depths == null || !depths.TryGetValue(a, out depthA))
                {
                    depthA = int.MaxValue;
                }

                if (depths == null || !depths.TryGetValue(b, out depthB))
                {
                    depthB = int.MaxValue;
                }

                return depthA != depthB ? depthA.CompareTo(depthB) : a.CompareTo(b);
            });
        }

        // A ring line as the replay splits it: f[0] the ring sequence, f[1] "Iv", f[2] the owner, f[3] the set.
        public static bool Parse(string[] f, out ulong owner, out List<ulong> items)
        {
            owner = 0uL;
            items = new List<ulong>();
            if (f == null || f.Length < 4 || f[1] != Kind
                || !ulong.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out owner) || owner == 0uL)
            {
                owner = 0uL;
                return false;
            }

            if (f[3] == "-")
            {
                return true;
            }

            string[] parts = f[3].Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                ulong id;
                if (!ulong.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out id) || id == 0uL)
                {
                    owner = 0uL;
                    items.Clear();
                    return false;
                }

                items.Add(id);
            }

            return true;
        }

        // What comes out of current and what goes in to make it target, each id once.
        public static void Diff(List<ulong> current, List<ulong> target, List<ulong> remove, List<ulong> add)
        {
            Dictionary<ulong, bool> want = new Dictionary<ulong, bool>();
            for (int i = 0; i < target.Count; i++)
            {
                want[target[i]] = true;
            }

            Dictionary<ulong, bool> have = new Dictionary<ulong, bool>();
            for (int i = 0; i < current.Count; i++)
            {
                if (have.ContainsKey(current[i]))
                {
                    continue;
                }

                have[current[i]] = true;
                if (!want.ContainsKey(current[i]))
                {
                    remove.Add(current[i]);
                }
            }

            Dictionary<ulong, bool> added = new Dictionary<ulong, bool>();
            for (int i = 0; i < target.Count; i++)
            {
                if (!have.ContainsKey(target[i]) && !added.ContainsKey(target[i]))
                {
                    added[target[i]] = true;
                    add.Add(target[i]);
                }
            }
        }
    }
}
