using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace DualRoute
{
    // Narrow HTTP/1.1 file response reader. Reject ambiguous framing. Nothing
    // is pipelined, so unsolicited bytes after the message forbid reuse.
    internal sealed class FileResponse
    {
        private readonly Stream stream;
        private readonly TransferResult result;
        private readonly Stopwatch clock;
        private readonly byte[] buffer = new byte[65536];
        private int pos, end;
        private double previous, reported;

        internal FileResponse(Stream stream, TransferResult result, Stopwatch clock)
        {
            this.stream = stream;
            this.result = result;
            result.ReadMs = 0;
            this.clock = clock;
        }

        private bool Fill()
        {
            if (pos < end) return true;
            pos = 0;
            long start = Stopwatch.GetTimestamp();
            end = stream.Read(buffer, 0, buffer.Length);
            result.ReadMs += (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            if (end == 0) return false;
            if (result.FirstByteMs < 0) result.FirstByteMs = clock.Elapsed.TotalMilliseconds;
            return true;
        }

        private byte Next()
        {
            if (!Fill()) throw new EndOfStreamException();
            return buffer[pos++];
        }

        private string Line()
        {
            var text = new StringBuilder();
            while (text.Length <= 8192)
            {
                byte c = Next();
                if (c == 13 && Next() == 10) return text.ToString();
                if (c < 32 && c != 9) break;
                text.Append((char)c);
            }
            throw new InvalidDataException();
        }

        private static void Require(bool condition)
        {
            if (!condition) throw new InvalidDataException();
        }

        private void Copy(Stream file, long size, IProgress<long> progress, CancellationToken token)
        {
            while (size > 0)
            {
                token.ThrowIfCancellationRequested();
                if (!Fill()) throw new EndOfStreamException();
                int count = (int)Math.Min(size, end - pos);
                try { file.Write(buffer, pos, count); }
                catch (IOException ex) { throw new InvalidOperationException("文件写入失败。", ex); }
                pos += count;
                size -= count;
                result.Bytes += count;
                double now = clock.Elapsed.TotalMilliseconds;
                if (previous > 0) result.LongestPauseMs = Math.Max(result.LongestPauseMs, now - previous);
                previous = now;
                if (progress != null && now - reported >= 100) { progress.Report(result.Bytes); reported = now; }
            }
        }

        internal bool Read(TransferRequest request, string part, CancellationToken token)
        {
            string status = Line();
            bool keep = status.StartsWith("HTTP/1.1 ", StringComparison.Ordinal);
            int code;
            Require(keep || status.StartsWith("HTTP/1.0 ", StringComparison.Ordinal));
            Require(status.Length >= 12 && (status.Length == 12 || status[12] == ' '));
            Require(Int32.TryParse(status.Substring(9, 3), NumberStyles.None, CultureInfo.InvariantCulture, out code));
            result.Status = code;
            if (code != 200) { result.ExitCode = 22; return false; }

            long length = -1;
            bool chunked = false;
            int limit = 65536;
            while (true)
            {
                string line = Line();
                if (line.Length == 0) break;
                limit -= line.Length + 2;
                int split = line.IndexOf(':');
                Require(limit >= 0 && split > 0);
                string name = line.Substring(0, split);
                foreach (char c in name)
                    Require(c >= 33 && c <= 126 && "()<>@,;:\\\"/[]?={} ".IndexOf(c) < 0);
                string value = line.Substring(split + 1).Trim(' ', '\t');
                switch (name.ToLowerInvariant())
                {
                    case "connection":
                        if (!value.Equals("keep-alive", StringComparison.OrdinalIgnoreCase)) keep = false;
                        break;
                    case "content-length":
                        Require(length == -1 && Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out length));
                        break;
                    case "transfer-encoding":
                        Require(!chunked && value.Equals("chunked", StringComparison.OrdinalIgnoreCase));
                        chunked = true;
                        break;
                    case "content-encoding":
                        Require(value.Equals("identity", StringComparison.OrdinalIgnoreCase));
                        break;
                }
            }
            Require(!chunked || length < 0);
            if (length >= 0 && length != request.ExpectedBytes) { result.ExitCode = 63; return false; }
            FileStream file;
            try { file = new FileStream(part, FileMode.Truncate, FileAccess.Write, FileShare.None); }
            catch (IOException ex) { throw new InvalidOperationException("无法打开临时文件。", ex); }
            try
            {
                if (chunked)
                {
                    while (true)
                    {
                        string line = Line();
                        int ext = line.IndexOf(';');
                        long size;
                        Require(Int64.TryParse(ext < 0 ? line : line.Substring(0, ext), NumberStyles.AllowHexSpecifier,
                            CultureInfo.InvariantCulture, out size) && size >= 0 && size <= request.ExpectedBytes - result.Bytes);
                        if (size == 0) break;
                        Copy(file, size, request.Progress, token);
                        Require(Next() == 13 && Next() == 10);
                    }
                    // Trailer fields aren't used; don't pool a connection carrying them.
                    string trailer;
                    while ((trailer = Line()).Length != 0)
                    {
                        keep = false;
                        limit -= trailer.Length + 2;
                        Require(limit >= 0 && trailer.IndexOf(':') > 0);
                    }
                }
                else
                {
                    Copy(file, length >= 0 ? length : request.ExpectedBytes, request.Progress, token);
                    if (length < 0) { keep = false; Require(!Fill()); }
                }
            }
            finally
            {
                // Flush/close can fail after a buffered Write succeeded. Never
                // learn a network failure or authorize a fallback from disk I/O.
                try { file.Dispose(); }
                catch (IOException ex) { throw new InvalidOperationException("无法保存临时文件。", ex); }
            }
            Require(pos == end);
            result.Success = result.Bytes == request.ExpectedBytes;
            result.ExitCode = result.Success ? 0 : 18;
            return keep;
        }
    }
}
