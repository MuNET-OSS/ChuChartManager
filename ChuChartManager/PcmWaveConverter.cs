using NAudio.Wave;

namespace ChuChartManager;

internal static class PcmWaveConverter
{
    internal static byte[] EnsurePcm16(byte[] wavData)
    {
        using var input = new WaveFileReader(new MemoryStream(wavData));
        if (input.WaveFormat.Encoding == WaveFormatEncoding.Pcm && input.WaveFormat.BitsPerSample == 16)
            return wavData;

        using var output = new MemoryStream();
        WaveFileWriter.WriteWavFileToStream(output, input.ToSampleProvider().ToWaveProvider16());
        return output.ToArray();
    }
}
