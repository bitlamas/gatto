using System.Buffers.Binary;
using System.Text;
using Gatto.Roles.Audition.Work;

namespace Gatto.Tests.Audition.Work;

public sealed class SpritesTests
{
    //a picture can carry the words it was made from, a date or a camera in a block of its own
    [Fact]
    public void A_PICTURE_HOLDS_ONLY_WHAT_DRAWS_IT()
    {
        var pictures = typeof(Sprites).Assembly.GetManifestResourceNames().Where(n => n.StartsWith("Gatto.Roles.Audition.Work.Art.", StringComparison.Ordinal)).ToArray();
        string[] names = ["desk", "hat", "keyboard", "laptop", "perch-hat", "perch", "walk", "wave"];
        Assert.Equal(names.Select(n => $"Gatto.Roles.Audition.Work.Art.{n}.png"), pictures.Order(StringComparer.Ordinal));
        foreach (var name in names)
        {
            var png = Sprites.Bytes(name);
            Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
            List<string> kinds = [];
            var at = 8;
            while (at < png.Length)
            {
                kinds.Add(Encoding.ASCII.GetString(png, at + 4, 4));
                at += 12 + (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at));
            }
            //nothing stands after the last block either
            Assert.Equal(png.Length, at);
            Assert.Equal("IEND", kinds[^1]);
            Assert.All(kinds, k => Assert.Contains(k, new[] { "IHDR", "PLTE", "tRNS", "IDAT", "IEND" }));
        }
        Assert.StartsWith("data:image/png;base64,iVBORw0KGgo", Sprites.Perch, StringComparison.Ordinal);
    }

    [Fact]
    public void FIVE_TURNS_GET_FIVE_CATS_AND_A_SIXTH_STARTS_AGAIN()
    {
        string[] all = [.. Enumerable.Range(0, 5).Select(Sprites.OfTurn), Sprites.Perch, Sprites.PerchHat, Sprites.Walk];
        Assert.Equal(8, all.Distinct().Count());
        Assert.Equal(Sprites.OfTurn(0), Sprites.OfTurn(5));
    }
}
