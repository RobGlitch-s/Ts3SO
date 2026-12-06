// C#2 ONLY (compiled into SimsOnlinePresentation.dll via build-presentation-module.ps1).
// Do NOT use var, LINQ, lambdas, async, auto-properties, #nullable, or SwallowedErrors.
using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.Gameplay.Services;
using Sims3.Gameplay.Utilities;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    /// <summary>
    /// suppresses client-local world services (NewspaperDelivery first, plus all
    /// Sims3.Gameplay.Services.Service instances) at the single Services.AllServices choke
    /// point when presenter mode is active on a client-role session.
    ///
    /// Disposes each suppressed service's alarms and removes it from Services.AllServices without
    /// exiting server-streamed situations or despawning streamed service NPCs. Leaves the server
    /// (PresenterOn() == false) untouched.
    /// </summary>
    internal static class WorldServiceSuppression
    {
        private static long sSuppressedCount;
        private static long sNewspaperSuppressed;
        private static long sPasses;
        private static long sErrors;
        private static int sLastSeenServiceCount = -1;
        private static string sLastService = "-";
        private static string sLastError = "-";

        internal static long SuppressedCount
        {
            get { return sSuppressedCount; }
        }

        internal static long NewspaperSuppressed
        {
            get { return sNewspaperSuppressed; }
        }

        internal static void Reset()
        {
            sLastSeenServiceCount = -1;
        }

        /// <summary>
        /// Ensures client-local world services in Services.AllServices are suppressed when
        /// presenter mode is active. Idempotent when Services.AllServices is already empty or
        /// unchanged since the last pass unless <paramref name="force"/> is true.
        /// </summary>
        internal static int EnsureClientServicesSuppressed(bool force)
        {
            if (!PresentationApi.PresenterOn())
            {
                return 0;
            }

            try
            {
                List<Service> all = Services.AllServices;
                if (all == null)
                {
                    sLastSeenServiceCount = 0;
                    return 0;
                }

                if (!force && all.Count == 0 && sLastSeenServiceCount == 0)
                {
                    return 0;
                }

                sPasses++;
                List<Service> snapshot = new List<Service>(all);
                int suppressedHere = 0;
                for (int i = 0; i < snapshot.Count; i++)
                {
                    Service service = snapshot[i];
                    if (service == null)
                    {
                        continue;
                    }

                    string fullName = service.GetType().FullName;
                    string typeName = (fullName != null && fullName.Length > 0) ? fullName : service.GetType().Name;
                    if (!ClientWorldServicePolicy.ShouldSuppressWorldService(true, true, typeName))
                    {
                        continue;
                    }

                    try
                    {
                        if (AlarmManager.Global != null)
                        {
                            AlarmManager.Global.OnDispose(service);
                        }

                        Services.Remove(service);
                        suppressedHere++;
                        sSuppressedCount++;
                        sLastService = service.GetType().Name;
                        if (fullName == "Sims3.Gameplay.Services.NewspaperDelivery"
                            || service.ServiceType == ServiceType.NewspaperDelivery)
                        {
                            sNewspaperSuppressed++;
                        }
                    }
                    catch (Exception ex)
                    {
                        // Individual service removal failure must not abort suppressing remaining services.
                        sErrors++;
                        sLastError = service.GetType().Name + ":" + ex.GetType().Name;
                    }
                }

                sLastSeenServiceCount = Services.AllServices != null ? Services.AllServices.Count : 0;
                return suppressedHere;
            }
            catch (Exception ex)
            {
                // World/Services may be tearing down between loads; count and surface in Report().
                sErrors++;
                sLastError = "pass:" + ex.GetType().Name;
                return 0;
            }
        }

        internal static string Report()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "worldServices=suppressed:" + sSuppressedCount.ToString(c)
                + ",newspaper:" + sNewspaperSuppressed.ToString(c)
                + ",passes:" + sPasses.ToString(c)
                + ",errors:" + sErrors.ToString(c)
                + ",last:" + sLastService
                + (sErrors > 0 ? ",lastErr:" + sLastError : string.Empty);
        }
    }
}
