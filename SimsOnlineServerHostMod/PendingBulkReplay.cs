using System;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // Owns the cursor between simulator updates. A failed native frame may have
    // applied its prefix. Advance once and present the independent later frames.
    internal sealed class PendingBulkReplay
    {
        private readonly string[][] mFrames;
        private int mNext;
        internal readonly string CorrelationId;
        internal string Report;
        internal string FirstFailure;

        internal PendingBulkReplay(string correlationId, string[][] frames)
        {
            CorrelationId = correlationId;
            mFrames = frames;
        }

        internal bool Complete { get { return mNext == mFrames.Length; } }

        internal void ApplyNext(Converter<string[], string> apply)
        {
            string[] frame = mFrames[mNext++];
            try
            {
                Report = apply(frame);
            }
            catch (Exception ex)
            {
                if (FirstFailure == null)
                    FirstFailure = "frame " + mNext.ToString(CultureInfo.InvariantCulture) + ": " + ex.Message;
            }
        }
    }
}
