using Sims3.SimIFace;

[assembly: Tunable]

namespace SimsOnlineServerHost
{
    public class Initializer
    {
        [Tunable]
        protected static bool kInstantiator = false;

        // Session L's startup method swap (MethodSwap.cs): the game's tuning loader sets this from the package's
        // Current_Tuning before any mod code runs, which is the only switch that reaches the mod before the world loads
        // (a boot sends no bridge command before LOAD_SAVE, and TS3's runtime has no environment reads). make-mod writes
        // it True when SIMSONLINE_METHOD_SWAP=1 is set on the build (Sims3PackageBuilder.InitializerXml).
        [Tunable]
        protected static bool kMethodSwap = false;

        public static bool MethodSwapWanted
        {
            get { return kMethodSwap; }
        }

        // The LoopIdle swap's own switch (MethodSwap.cs, ): the package builder writes it True unless
        // SIMSONLINE_LOOPIDLE_SWAP=0 is set on the build (on by default since 2026-11-16).
        [Tunable]
        protected static bool kLoopIdleSwap = false;

        public static bool LoopIdleSwapWanted
        {
            get { return kLoopIdleSwap; }
        }

        // The outfit swap's own switch (MethodSwap.cs): the package builder writes it True unless
        // SIMSONLINE_OUTFIT_SWAP=0 is set on the build (on by default since 2026-11-16).
        [Tunable]
        protected static bool kOutfitReasonSwap = false;

        public static bool OutfitReasonSwapWanted
        {
            get { return kOutfitReasonSwap; }
        }

        // The insert-gate swap's own switch (MethodSwap.cs, W2): the package builder writes it True unless
        // SIMSONLINE_INSERT_SWAP=0 is set on the build. It installs only where the gameplay fork is absent.
        [Tunable]
        protected static bool kInsertGateSwap = false;

        public static bool InsertGateSwapWanted
        {
            get { return kInsertGateSwap; }
        }

        // The exit-reason watch's switch (MethodSwap.cs, 2026-12-06): the package builder writes it True unless
        // SIMSONLINE_EXIT_WATCH=0 is set on the build. Observation only: it never changes a Sim's exit reasons.
        [Tunable]
        protected static bool kExitReasonWatch = false;

        public static bool ExitReasonWatchWanted
        {
            get { return kExitReasonWatch; }
        }

        private static bool sInitialized;

        static Initializer()
        {
            Initialise();
        }

        public static void Initialise()
        {
            if (sInitialized)
            {
                return;
            }

            ServerHostMain.Initialise();
            sInitialized = true;
        }
    }
}
