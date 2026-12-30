using Tidegate.Core;

namespace Tidegate.Tests;

// The fixtures are synthetic data packed with Windows' makecab, so the decoders are checked against an independent encoder.
public class CabinetTests
{
    static string Dir => Path.Combine(AppContext.BaseDirectory, "fixtures");
    public static TheoryData<string> Cabs() => [.. Directory.GetFiles(Dir, "*.cab").Select(f => Path.GetFileName(f)!)];

    [Theory, MemberData(nameof(Cabs))]
    public void Extracts_exactly_what_was_packed(string cab)
    {
        var expected = File.ReadAllBytes(Path.Combine(Dir, cab.Split('.')[0] + ".bin"));
        Assert.Equal(expected, Cabinet.ExtractFirstFile(File.ReadAllBytes(Path.Combine(Dir, cab))));
    }

    [Theory, MemberData(nameof(Cabs))]
    public void Damaged_input_gives_a_clean_error(string cab)
    {
        var good = File.ReadAllBytes(Path.Combine(Dir, cab));
        var random = new Random(1);
        for (int i = 0; i < 60; i++)
        {
            var bad = i % 2 == 0 ? good[..random.Next(good.Length)] : (byte[])good.Clone();
            for (int k = 0; k < 3 && bad.Length > 0; k++) bad[random.Next(bad.Length)] ^= (byte)random.Next(1, 256);
            try { Cabinet.ExtractFirstFile(bad); } catch (InvalidDataException) { } catch (EndOfStreamException) { }
        }
    }
}
