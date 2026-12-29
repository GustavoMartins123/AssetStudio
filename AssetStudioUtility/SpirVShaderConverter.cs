using SpirV;
using System;
using System.IO;
using System.Text;

namespace AssetStudio
{
    public static class SpirVShaderConverter
    {
        public static string Convert(byte[] m_ProgramCode)
        {
            var text = new StringBuilder();
            InvalidDataException? failure = null;
            foreach (var snippet in UnityShaderPayload.Extract(m_ProgramCode))
            {
                if (snippet.Error != null)
                {
                    failure ??= UnityShaderPayload.Error(snippet);
                    System.Diagnostics.Trace.TraceWarning(UnityShaderPayload.Error(snippet).Message);
                    continue;
                }
                try
                {
                    using var stream = new MemoryStream(snippet.Bytes!, writable: false);
                    var disassembly = new Disassembler().Disassemble(Module.ReadFrom(stream), DisassemblyOptions.Default);
                    text.Append(disassembly.Replace("\r\n", "\n"));
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
                {
                    var error = new InvalidDataException($"Could not disassemble shader slot {snippet.Slot}.", ex);
                    failure ??= error;
                    System.Diagnostics.Trace.TraceWarning(error.ToString());
                }
            }
            if (text.Length == 0 && failure != null) throw failure;
            return text.ToString();
        }
    }
}
