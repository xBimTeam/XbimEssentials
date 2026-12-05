using System;
using System.IO;
using System.IO.Compression;
using FluentAssertions;
using Xbim.IO.SQLite.Step21;
using Xunit;

namespace Xbim.IO.SQLite.Tests
{
    public class ForwardReadBytesProviderTests
    {
        [Fact]
        public void Constructor_StartsAtCurrentPositionAndResetDoesNotChangeReadState()
        {
            using var stream = new MemoryStream(new byte[] { 10, 20, 30 });
            stream.Position = 1;
            var provider = new ForwardReadBytesProvider(stream);
            provider.Position.Should().Be(0);
            provider.ReadByte().Should().Be(20);

            Action reset = () => provider.Reset();
            reset.Should().Throw<NotSupportedException>();
            provider.Position.Should().Be(1);
            provider.ReadByte().Should().Be(30);
            provider.ReadByte().Should().Be(-1);
            reset.Should().Throw<NotSupportedException>();
            provider.Position.Should().Be(2);
            provider.ReadByte().Should().Be(-1);
        }

        [Fact]
        public void Constructor_ReadsNonSeekableStream()
        {
            using var compressed = new MemoryStream();
            using (var writer = new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true))
                writer.Write(new byte[] { 42, 43 }, 0, 2);
            compressed.Position = 0;
            using var stream = new GZipStream(compressed, CompressionMode.Decompress);
            stream.CanSeek.Should().BeFalse();
            var provider = new ForwardReadBytesProvider(stream);

            provider.ReadByte().Should().Be(42);
            Action reset = () => provider.Reset();
            reset.Should().Throw<NotSupportedException>();
            provider.ReadByte().Should().Be(43);
            provider.ReadByte().Should().Be(-1);
        }

        [Fact]
        public void ResetDuringPrefetch_DoesNotSkipBufferedData()
        {
            const int pageSize = 4 * 1024 * 1024;
            var bytes = new byte[pageSize + 1];
            bytes[0] = 10;
            bytes[pageSize - 1] = 20;
            bytes[pageSize] = 30;
            using var stream = new MemoryStream(bytes);
            var provider = new ForwardReadBytesProvider(stream);
            provider.ReadByte().Should().Be(10);
            Action reset = () => provider.Reset();
            reset.Should().Throw<NotSupportedException>();
            provider.Position.Should().Be(1);

            for (var i = 1; i < pageSize - 1; i++)
                if (provider.ReadByte() != 0)
                    throw new InvalidOperationException($"Unexpected byte at position {i}.");
            provider.ReadByte().Should().Be(20);
            provider.ReadByte().Should().Be(30);
            provider.ReadByte().Should().Be(-1);
            provider.Position.Should().Be(pageSize + 1);
        }
    }
}
