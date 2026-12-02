using System.Buffers;
using System.Text;
using System.Text.Json;

namespace RandomEverywhereInstaller.Infrastructure.Installer;

/// <summary>Best-effort diagnostic details; never builds the complete unbounded JSON first.</summary>
internal static class InstallerDiagnosticDetails
{
    internal const int MaximumBytes = 4096;
    private static readonly JsonSerializerOptions Options = new() { MaxDepth = 16 };

    internal static string Format(object? data)
    {
        if (data is null) return string.Empty;
        try
        {
            var output = new LimitedBuffer();
            using (var writer = new Utf8JsonWriter(output))
            {
                JsonSerializer.Serialize(writer, data, Options);
                writer.Flush();
            }
            return " Data=" + Encoding.UTF8.GetString(output.Written);
        }
        catch (DetailBudgetExceededException) { return " [diagnostic details truncated]"; }
        catch (Exception)
        {
            // Optional getters/enumerators may throw IO, access, cancellation or
            // custom exceptions. Their diagnostic failure must not replace the
            // actual operation/rollback outcome or recurse into the logger.
            return " [diagnostic details unavailable]";
        }
    }

    private sealed class DetailBudgetExceededException : Exception { }

    private sealed class LimitedBuffer : IBufferWriter<byte>
    {
        private readonly byte[] buffer = new byte[MaximumBytes];
        private int written;
        internal ReadOnlySpan<byte> Written => buffer.AsSpan(0, written);
        public void Advance(int count)
        {
            if (count < 0 || count > buffer.Length - written) throw new DetailBudgetExceededException();
            written += count;
        }
        public Memory<byte> GetMemory(int sizeHint = 0)
        { Check(sizeHint); return buffer.AsMemory(written); }
        public Span<byte> GetSpan(int sizeHint = 0)
        { Check(sizeHint); return buffer.AsSpan(written); }
        private void Check(int sizeHint)
        {
            if (sizeHint < 0 || Math.Max(1, sizeHint) > buffer.Length - written)
                throw new DetailBudgetExceededException();
        }
    }
}
