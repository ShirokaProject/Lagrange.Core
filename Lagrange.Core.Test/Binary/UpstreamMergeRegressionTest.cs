using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Lagrange.Core.Message;
using Lagrange.Core.Message.Entities;
using Lagrange.Core.Utility.Binary;

namespace Lagrange.Core.Test.Binary;

public class UpstreamMergeRegressionTest
{
    [Test]
    public void DefaultPacketGrowsFromZeroCapacity()
    {
        using var packet = new BinaryPacket();
        packet.Write<uint>(0x01020304);
        packet.Write("hello"u8);

        Assert.That(packet.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4, 104, 101, 108, 108, 111 }));
    }

    [Test]
    public void RepeatedGrowthPreservesPreviouslyWrittenBytes()
    {
        var data = Enumerable.Range(0, 70000).Select(i => (byte)(i % 251)).ToArray();
        using var packet = new BinaryPacket(1);
        packet.Write(data.AsSpan(0, 1));
        packet.Write(data.AsSpan(1, 4095));
        packet.Write(data.AsSpan(4096));

        Assert.That(packet.ToArray(), Is.EqualTo(data));
    }

    [TestCase(1)]
    [TestCase(10000)]
    public void LightAppBuilderPreservesUtf8PayloadInCompressedWireFormat(int repeat)
    {
        var json = JsonSerializer.Serialize(new { app = "com.tencent.music.lua", text = string.Concat(Enumerable.Repeat("音乐🎵", repeat)) });
        var builder = new MessageBuilder();
        Assert.That(builder.LightApp(json), Is.SameAs(builder));
        var chain = builder.Build();
        Assert.That(chain, Has.Count.EqualTo(1));
        Assert.That(chain[0], Is.TypeOf<LightAppEntity>());
        var app = (LightAppEntity)chain[0];
        var elems = ((IMessageEntity)app).Build();
        Assert.That(elems, Has.Length.EqualTo(1));
        var bytes = elems[0].LightAppElem!.BytesData.ToArray();
        Assert.That(bytes[0], Is.EqualTo(1));
        using var input = new MemoryStream(bytes, 1, bytes.Length - 1);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(zlib, Encoding.UTF8);
        Assert.That(reader.ReadToEnd(), Is.EqualTo(json));
    }
}
