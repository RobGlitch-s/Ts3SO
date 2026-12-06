using System;
using System.IO;
using System.Text;

namespace SimsOnlineServerHost
{
    // Shared with the controller. Each member is the UTF-8 body of one ordinary SACS_REPLAY
    // frame. A byte count followed by a little-endian ushort length per body keeps the same
    // newline decoding and end-of-batch work on either transport.
    public static class ReplayBatchGroup
    {
        public const int MaxBatches = 8;
        public const int ExtendedMaxBatches = 32;
        public const string BulkCapability = "sacs-replay-bulk=1";
        public const string ExtendedCapability = "sacs-replay-bulk-max=32";
        public const int MaxBatchBytes = 1700;
        public const int MaxPayloadBytes = 1 + MaxBatches * (2 + MaxBatchBytes);
        public const int ExtendedMaxPayloadBytes = 1 + ExtendedMaxBatches * (2 + MaxBatchBytes);
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static byte[] Encode(string[][] batches)
        {
            return Encode(batches, MaxBatches);
        }

        public static byte[] Encode(string[][] batches, int maxBatches)
        {
            if ((maxBatches != MaxBatches && maxBatches != ExtendedMaxBatches)
                || batches == null || batches.Length < 1 || batches.Length > maxBatches)
                throw new ArgumentException("Invalid replay batch count.", "batches");

            using (MemoryStream output = new MemoryStream())
            {
                output.WriteByte((byte)batches.Length);
                foreach (string[] lines in batches)
                {
                    if (lines == null || lines.Length == 0 || lines.Length - 1 > MaxBatchBytes)
                        throw new ArgumentException("Invalid replay batch.", "batches");

                    int remaining = MaxBatchBytes - (lines.Length - 1);
                    foreach (string line in lines)
                    {
                        if (line == null) continue; // String.Join treats null as an empty field.
                        int size = Encoding.UTF8.GetByteCount(line);
                        if (size > remaining)
                            throw new ArgumentException("Replay batch exceeds its byte limit.", "batches");
                        remaining -= size;
                    }

                    byte[] body = Encoding.UTF8.GetBytes(string.Join("\n", lines));
                    output.WriteByte((byte)(body.Length & 255));
                    output.WriteByte((byte)(body.Length >> 8));
                    output.Write(body, 0, body.Length);
                }
                return output.ToArray();
            }
        }

        public static string[][] Decode(byte[] payload)
        {
            return Decode(payload, MaxBatches);
        }

        public static string[][] Decode(byte[] payload, int maxBatches)
        {
            if ((maxBatches != MaxBatches && maxBatches != ExtendedMaxBatches)
                || payload == null || payload.Length == 0 || payload.Length > 1 + maxBatches * (2 + MaxBatchBytes))
                throw new FormatException("Invalid replay group size.");

            int count = payload[0];
            if (count < 1 || count > maxBatches)
                throw new FormatException("Invalid replay batch count.");

            string[][] batches = new string[count][];
            int at = 1;
            for (int i = 0; i < count; i++)
            {
                if (payload.Length - at < 2)
                    throw new FormatException("Missing replay batch length.");
                int length = payload[at] | (payload[at + 1] << 8);
                at += 2;
                if (length > MaxBatchBytes || payload.Length - at < length)
                    throw new FormatException("Invalid replay batch length.");

                batches[i] = StrictUtf8.GetString(payload, at, length).Split('\n');
                at += length;
            }
            if (at != payload.Length)
                throw new FormatException("Trailing data after replay batches.");
            return batches;
        }
    }
}
