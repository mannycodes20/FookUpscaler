//
// VideoPatcher.cs - FOOK Upscaler
// C# MP4 Patcher - patches timescale and duration in MP4 atoms.
// Based on original by Editing News, Evilfy (GPL v3.0)
// Modified by Emmanuel for FOOK Upscaler - 2026
// Distributed under the terms of the GNU General Public License v3.0.
// See https://www.gnu.org/licenses/gpl-3.0.html for details.
//

using System;
using System.Buffers.Binary;
using System.IO;

namespace FookUpscaler
{
    /// <summary>
    /// Provides static methods to patch timescale and duration values in MP4 container atoms ('mvhd' and 'mdhd').
    /// </summary>
    public static class VideoPatcher
    {
        /// <summary>
        /// Patches an MP4 file by modifying the timescale and duration in 'mvhd' and 'mdhd' atoms.
        /// </summary>
        public static bool PatchMp4(string inputFilename, string outputFilename, double? scaleFactor = null, Action<string>? logAction = null)
        {
            logAction?.Invoke($"Starting patch process for: {Path.GetFileName(inputFilename)}");

            byte[] data;
            try
            {
                data = File.ReadAllBytes(inputFilename);
                logAction?.Invoke($"Successfully read {data.Length} bytes from the input file.");
            }
            catch (IOException ex)
            {
                logAction?.Invoke($"[ERROR] Failed to read input file '{inputFilename}': {ex.Message}");
                return false;
            }

            int patchedMvhd = PatchAtom("mvhd", data, scaleFactor, logAction);
            int patchedMdhd = PatchAtom("mdhd", data, scaleFactor, logAction);
            int totalPatched = patchedMvhd + patchedMdhd;
            logAction?.Invoke($"Patching complete. Total atoms patched: {totalPatched}.");

            if (totalPatched == 0)
                logAction?.Invoke("[WARNING] No 'mvhd' or 'mdhd' atoms were found or patched.");

            try
            {
                File.WriteAllBytes(outputFilename, data);
                logAction?.Invoke($"Patched file written to: {outputFilename}");
                return true;
            }
            catch (IOException ex)
            {
                logAction?.Invoke($"[ERROR] Failed to write output file '{outputFilename}': {ex.Message}");
                return false;
            }
        }

        private static int PatchAtom(string atomName, byte[] data, double? scaleFactor, Action<string>? logAction)
        {
            int patchCount = 0;
            int startIndex = 0;
            byte[] atomBytes = System.Text.Encoding.UTF8.GetBytes(atomName);

            while (true)
            {
                int foundIndex = IndexOfSequence(data, atomBytes, startIndex);
                if (foundIndex == -1) break;

                int headerOffset = foundIndex - 4;
                if (headerOffset < 0) { startIndex = foundIndex + 4; continue; }
                if (headerOffset + 4 > data.Length) { startIndex = foundIndex + 4; continue; }

                int boxSize = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(headerOffset, 4));
                if (boxSize < 8) { startIndex = foundIndex + 4; continue; }
                if (headerOffset + 8 >= data.Length) { startIndex = foundIndex + 4; continue; }

                byte version = data[headerOffset + 8];

                if (version == 0)
                {
                    const int timescaleOffset32 = 20;
                    const int durationOffset32 = 24;
                    if (headerOffset + durationOffset32 + 4 > data.Length) { startIndex = foundIndex + 4; continue; }

                    uint oldTimescale = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(headerOffset + timescaleOffset32, 4));
                    uint oldDuration  = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(headerOffset + durationOffset32, 4));
                    double scale = scaleFactor ?? (30000.0 / oldTimescale);
                    uint newTimescale = (uint)(oldTimescale * scale);
                    uint newDuration  = (uint)(oldDuration  * scale);
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(headerOffset + timescaleOffset32, 4), newTimescale);
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(headerOffset + durationOffset32,  4), newDuration);
                    logAction?.Invoke($" -> Patched '{atomName}' (v0): timescale {oldTimescale}->{newTimescale}, duration {oldDuration}->{newDuration}");
                    patchCount++;
                }
                else if (version == 1)
                {
                    const int timescaleOffset64 = 28;
                    const int durationOffset64  = 32;
                    if (headerOffset + durationOffset64 + 8 > data.Length) { startIndex = foundIndex + 4; continue; }

                    uint  oldTimescale = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(headerOffset + timescaleOffset64, 4));
                    ulong oldDuration  = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(headerOffset + durationOffset64,  8));
                    double scale = scaleFactor ?? (30000.0 / oldTimescale);
                    uint  newTimescale = (uint) (oldTimescale * scale);
                    ulong newDuration  = (ulong)(oldDuration  * scale);
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(headerOffset + timescaleOffset64, 4), newTimescale);
                    BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(headerOffset + durationOffset64,  8), newDuration);
                    logAction?.Invoke($" -> Patched '{atomName}' (v1): timescale {oldTimescale}->{newTimescale}, duration {oldDuration}->{newDuration}");
                    patchCount++;
                }
                else
                {
                    logAction?.Invoke($" -> Found '{atomName}' with unknown version {version}; skipping.");
                }
                startIndex = foundIndex + 4;
            }
            return patchCount;
        }

        private static int IndexOfSequence(byte[] buffer, byte[] pattern, int startIndex)
        {
            if (buffer == null || pattern == null || buffer.Length == 0 || pattern.Length == 0 || pattern.Length > buffer.Length - startIndex)
                return -1;
            for (int i = startIndex; i <= buffer.Length - pattern.Length; i++)
            {
                bool found = true;
                for (int j = 0; j < pattern.Length; j++)
                    if (buffer[i + j] != pattern[j]) { found = false; break; }
                if (found) return i;
            }
            return -1;
        }
    }
}
