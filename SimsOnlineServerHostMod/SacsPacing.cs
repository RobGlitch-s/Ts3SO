using System;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // The pacing switches (native version 19, SimLink/src/pacing.cpp; why: pacing_logic.h and
    // internal documentation). Both opt-in in the game's environment at boot:
    // SIMLINK_TIMERQOS=1 opts the process out of Windows power throttling and holds a 1 ms timer; SIMLINK_PACEPROBE=1
    // times Sleep(1) and Sleep(10) once a second with the window's state.
    //
    // Status field (SACS_RECORDER status):
    //   pacing=qos:N,qosErr:N,timer:N,probe:N,samples:N,window:N,fg:N/M,sleep1:P50/MAXus,sleep10:P50/MAXus
    // qos: 0 not asked, 1 installed, 2 kill switch, 3 no SetProcessInformation, 4 refused (qosErr = GetLastError).
    // timer: 1 SimLink holds timeBeginPeriod(1), 0 not asked, negative the call's error. probe: 0 off, 1 running,
    // 2 failed. window: the newest sample's bits (1 foreground, 2 visible, 4 minimized, 8 window found). fg: of the M
    // samples held (the newest 60, one a second), N were in the foreground. sleep1/sleep10: microseconds over them.
    // With SIMLINK_RENDERPROBE=1 also: render (0 off, 1 running, 2 failed, 3 another build, 4 waiting for the game),
    // publishes, publish:P50/P99/MAXus between the sim's published frames, late:NxP50/P99/MAXus (late episodes: the
    // render clock held on the newest frame, so the screen froze; how long each lasted), latePermille (share of the
    // probe's run spent late), polls and pollP99 (the probe's own poll gap: its resolution).
    internal static class SacsPacing
    {
        internal static string Describe()
        {
            if (!SimLinkShadow.Native19Ready)
            {
                return "pacing=off,ready=0";
            }

            try
            {
                CultureInfo c = CultureInfo.InvariantCulture;
                int samples = SimLinkShadow.Pacing(4);
                int held = samples < 60 ? samples : 60;
                return "pacing=qos:" + SimLinkShadow.Pacing(0).ToString(c) + ",qosErr:" + SimLinkShadow.Pacing(1).ToString(c)
                    + ",timer:" + SimLinkShadow.Pacing(2).ToString(c) + ",probe:" + SimLinkShadow.Pacing(3).ToString(c)
                    + ",samples:" + samples.ToString(c) + ",window:" + SimLinkShadow.Pacing(5).ToString(c)
                    + ",fg:" + SimLinkShadow.Pacing(10).ToString(c) + "/" + held.ToString(c)
                    + ",sleep1:" + SimLinkShadow.Pacing(6).ToString(c) + "/" + SimLinkShadow.Pacing(7).ToString(c) + "us"
                    + ",sleep10:" + SimLinkShadow.Pacing(8).ToString(c) + "/" + SimLinkShadow.Pacing(9).ToString(c) + "us"
                    + ",render:" + SimLinkShadow.Pacing(11).ToString(c) + ",publishes:" + SimLinkShadow.Pacing(12).ToString(c)
                    + ",publish:" + SimLinkShadow.Pacing(13).ToString(c) + "/" + SimLinkShadow.Pacing(14).ToString(c)
                    + "/" + SimLinkShadow.Pacing(15).ToString(c) + "us"
                    + ",late:" + SimLinkShadow.Pacing(16).ToString(c) + "x" + SimLinkShadow.Pacing(17).ToString(c)
                    + "/" + SimLinkShadow.Pacing(18).ToString(c) + "/" + SimLinkShadow.Pacing(19).ToString(c) + "us"
                    + ",latePermille:" + SimLinkShadow.Pacing(20).ToString(c) + ",polls:" + SimLinkShadow.Pacing(21).ToString(c)
                    + ",pollP99:" + SimLinkShadow.Pacing(22).ToString(c) + "us";
            }
            catch (Exception ex)
            {
                return "pacing=error:" + ex.GetType().Name;
            }
        }
    }
}
