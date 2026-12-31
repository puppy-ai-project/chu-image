using ImageGlass.Common.ServiceProviders;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace ImageGlass.Mac.Common.ServiceProviders;

internal sealed partial class MacOcrProvider : IOcrProvider
{
    [LibraryImport("ChuOcr", EntryPoint = "chuRecognize")]
    private static unsafe partial nint Recognize(byte* bytes, int length);

    public unsafe Task<List<OcrWord>> RecognizeAsync(byte[] png)
    {
        nint result;
        fixed (byte* ptr = png) result = Recognize(ptr, png.Length);
        if (result == 0) throw new InvalidOperationException("Vision failed");
        string data;
        try { data = Marshal.PtrToStringUTF8(result)!; }
        finally { NativeMemory.Free((void*)result); }

        static double Number(string s) => double.Parse(s, CultureInfo.InvariantCulture);
        var words = new List<OcrWord>();
        foreach (var row in data.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = row.Split('\t', 7);
            words.Add(new(f[6], new(Number(f[2]), Number(f[3]), Number(f[4]), Number(f[5])),
                int.Parse(f[0], CultureInfo.InvariantCulture), f[1] == "1"));
        }
        return Task.FromResult(words);
    }
}
