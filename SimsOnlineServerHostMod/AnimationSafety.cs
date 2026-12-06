// C#2 ONLY. Engine-free; source-linked into DedicatedServer.Tests (Linked\AnimationSafety.cs).
// NO var, NO LINQ, NO lambdas, NO auto-properties, NO #nullable, NO engine types.
using System;
using System.Collections.Generic;

namespace SimsOnlineServerHost
{
    /// <summary>
    /// Cleanroom animation safety guards for playback speed clamping and StopAllAnimation validation/debouncing.
    /// </summary>
    internal static class AnimationSafety
    {
        internal delegate bool ObjectValidityCheck(ulong objectId);

        internal const float DefaultTimeScale = 1.0f;
        internal const float MinTimeScale = 0.01f;
        internal const float MaxTimeScale = 100.0f;
        internal const long DefaultDebounceWindowMs = 50L;
        internal const int DefaultMaxTrackedObjects = 512;

        /// <summary>
        /// Clamp non-finite or extreme animation playback speeds into a safe finite range [0.01f, 100.0f].
        /// </summary>
        internal static float ClampTimeScale(float timeScale)
        {
            if (float.IsNaN(timeScale) || float.IsInfinity(timeScale))
            {
                return DefaultTimeScale;
            }

            if (timeScale < MinTimeScale)
            {
                return MinTimeScale;
            }

            if (timeScale > MaxTimeScale)
            {
                return MaxTimeScale;
            }

            return timeScale;
        }

        internal static long UtcNowMs()
        {
            return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        }

        /// <summary>
        /// Per-boundary StopAllAnimation safety guard: validates object handles and debounces redundant
        /// rapid-repeat stop bursts mid-transition while preserving genuine gameplay stop transitions.
        /// </summary>
        internal sealed class StopAllGuard
        {
            private readonly long mDebounceWindowMs;
            private readonly int mMaxTrackedObjects;
            private readonly Dictionary<ulong, long> mLastStopMs = new Dictionary<ulong, long>();
            private readonly object mLock = new object();
            private long mAllowedCount;
            private long mSuppressedInvalidCount;
            private long mSuppressedDebounceCount;

            internal StopAllGuard()
                : this(DefaultDebounceWindowMs, DefaultMaxTrackedObjects)
            {
            }

            internal StopAllGuard(long debounceWindowMs, int maxTrackedObjects)
            {
                mDebounceWindowMs = debounceWindowMs < 0L ? 0L : debounceWindowMs;
                mMaxTrackedObjects = maxTrackedObjects < 1 ? 1 : maxTrackedObjects;
            }

            internal long AllowedCount
            {
                get
                {
                    lock (mLock)
                    {
                        return mAllowedCount;
                    }
                }
            }

            internal long SuppressedInvalidCount
            {
                get
                {
                    lock (mLock)
                    {
                        return mSuppressedInvalidCount;
                    }
                }
            }

            internal long SuppressedDebounceCount
            {
                get
                {
                    lock (mLock)
                    {
                        return mSuppressedDebounceCount;
                    }
                }
            }

            internal int TrackedCount
            {
                get
                {
                    lock (mLock)
                    {
                        return mLastStopMs.Count;
                    }
                }
            }

            /// <summary>
            /// Verify valid object handle and debounce redundant rapid-repeat StopAllAnimation bursts per object.
            /// </summary>
            internal bool ShouldForward(ulong objectId, long nowMs, ObjectValidityCheck isValid)
            {
                if (objectId == 0uL)
                {
                    lock (mLock)
                    {
                        mSuppressedInvalidCount++;
                    }

                    return false;
                }

                if (isValid != null)
                {
                    bool valid = false;
                    try
                    {
                        valid = isValid(objectId);
                    }
                    catch (Exception)
                    {
                        // Validity probe faulted; fail closed as an invalid handle.
                        valid = false;
                    }

                    if (!valid)
                    {
                        lock (mLock)
                        {
                            mSuppressedInvalidCount++;
                        }

                        return false;
                    }
                }

                lock (mLock)
                {
                    long lastMs;
                    bool hadEntry = mLastStopMs.TryGetValue(objectId, out lastMs);
                    if (hadEntry && mDebounceWindowMs > 0L && nowMs >= lastMs && (nowMs - lastMs) < mDebounceWindowMs)
                    {
                        mSuppressedDebounceCount++;
                        return false;
                    }

                    if (!hadEntry && mLastStopMs.Count >= mMaxTrackedObjects)
                    {
                        PruneExpiredOrOldestLocked(nowMs);
                    }

                    mLastStopMs[objectId] = nowMs;
                    mAllowedCount++;
                    return true;
                }
            }

            /// <summary>
            /// Clear any active stop-all debounce window when new animation activity begins on an object,
            /// preserving genuine stop-play-stop gameplay transitions even inside a short window.
            /// </summary>
            internal void NoteActivity(ulong objectId)
            {
                if (objectId == 0uL)
                {
                    return;
                }

                lock (mLock)
                {
                    mLastStopMs.Remove(objectId);
                }
            }

            internal void Clear()
            {
                lock (mLock)
                {
                    mLastStopMs.Clear();
                    mAllowedCount = 0L;
                    mSuppressedInvalidCount = 0L;
                    mSuppressedDebounceCount = 0L;
                }
            }

            private void PruneExpiredOrOldestLocked(long nowMs)
            {
                if (mDebounceWindowMs > 0L)
                {
                    List<ulong> expired = new List<ulong>();
                    foreach (KeyValuePair<ulong, long> entry in mLastStopMs)
                    {
                        if (nowMs < entry.Value || (nowMs - entry.Value) >= mDebounceWindowMs)
                        {
                            expired.Add(entry.Key);
                        }
                    }

                    for (int i = 0; i < expired.Count; i++)
                    {
                        mLastStopMs.Remove(expired[i]);
                    }
                }

                if (mLastStopMs.Count < mMaxTrackedObjects)
                {
                    return;
                }

                ulong oldestKey = 0uL;
                long oldestMs = long.MaxValue;
                bool hasOldest = false;
                foreach (KeyValuePair<ulong, long> entry in mLastStopMs)
                {
                    if (!hasOldest || entry.Value < oldestMs)
                    {
                        oldestKey = entry.Key;
                        oldestMs = entry.Value;
                        hasOldest = true;
                    }
                }

                if (hasOldest)
                {
                    mLastStopMs.Remove(oldestKey);
                }
            }
        }
    }
}
