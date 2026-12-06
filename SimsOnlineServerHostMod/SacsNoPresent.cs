using System;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // The main loop's draw-and-present skip (native version 20, SimLink/src/no_present.cpp, SIMLINK_NOPRESENT=1 in the
    // server game's environment at boot; never on a client): the main loop no longer draws its window tree or presents
    // a frame, while every service and the clock still run (no_present_logic.h). The mod only reports it.
    //
    // Status field (SACS_RECORDER status): noPresent=on|off,installed=N,site=N,sites=N. installed is SimLink's install
    // state (1 installed; 0 not attempted: no SIMLINK_NOPRESENT=1; 2 kill switch, 3 another build, 4 a byte mismatch
    // at row `site`, 5 a page that could not be made writable, 6 exception); sites is the rows written: 1 when on.
    internal static class SacsNoPresent
    {
        internal static string Describe()
        {
            if (!SimLinkShadow.Native20Ready)
            {
                return "noPresent=off,ready=0";
            }

            try
            {
                CultureInfo c = CultureInfo.InvariantCulture;
                int state = SimLinkShadow.NoPresent(0);
                int installed = state & 0xFF;
                return "noPresent=" + (installed == 1 ? "on" : "off") + ",installed=" + installed.ToString(c)
                    + ",site=" + (state >> 8).ToString(c) + ",sites=" + SimLinkShadow.NoPresent(1).ToString(c);
            }
            catch (Exception ex)
            {
                return "noPresent=error:" + ex.GetType().Name;
            }
        }
    }
}
