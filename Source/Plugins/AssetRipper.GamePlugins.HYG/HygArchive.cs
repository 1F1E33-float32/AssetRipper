using System.Buffers.Binary;
using AssetRipper.GamePlugins.Mhy;
using AssetRipper.Import.GamePlugins;
using AssetRipper.IO.Files;
using ZstdSharp;

namespace AssetRipper.GamePlugins.HYG;

internal sealed class HygArchive(string path) : UnityFsGameArchive(path)
{
	internal static ReadOnlySpan<byte> Signature => [0xC3, 0x9C, 0xC3, 0xA3, 0xC3, 0x8A, 0];

	protected override BundleHeader ReadHeader(BinaryReader reader)
	{
		// UnityPlayer RVA 0x71FD00: signature, BE version, BE seed, encrypted 32-byte header.
		if (!reader.ReadBytes(Signature.Length).AsSpan().SequenceEqual(Signature))
		{
			throw new InvalidDataException($"{Name}: invalid HYG bundle signature.");
		}
		uint version = BinaryPrimitives.ReverseEndianness(reader.ReadUInt32());
		if (version != 0)
		{
			throw new NotSupportedException($"{Name}: unsupported HYG bundle version {version}.");
		}
		ulong seed = BinaryPrimitives.ReverseEndianness(reader.ReadUInt64());
		Span<byte> key = stackalloc byte[16];
		BinaryPrimitives.WriteUInt64LittleEndian(key, seed);
		BinaryPrimitives.WriteUInt64LittleEndian(key[8..], version);
		byte[] header = reader.ReadBytes(32);
		if (header.Length != 32)
		{
			throw new InvalidDataException($"{Name}: truncated HYG bundle header.");
		}
		MhyBundleCipher.Decrypt(header, key);
		ulong size = BinaryPrimitives.ReadUInt64LittleEndian(header);
		int compressed = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
		int raw = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
		uint flags = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
		if (size < 64 || size > uint.MaxValue)
		{
			throw new InvalidDataException($"{Name}: invalid HYG bundle size {size}.");
		}
		if ((flags & 0xC00) != 0xC00 || (flags & ~0xE7FU) != 0)
		{
			throw new NotSupportedException($"{Name}: unsupported HYG bundle flags 0x{flags:X}.");
		}
		// RVA 0x71DEB0 aligns this variant to 64 bytes; 0xC00 identifies the custom signature.
		return new((long)size, compressed, raw, (int)(flags & ~0xC00U), 8);
	}

	protected override bool IsSupportedCompression(int compression) => base.IsSupportedCompression(compression) || compression is 5 or 6;

	protected override byte[] Decode(byte[] packed, int rawSize, int compression)
	{
		if (compression == 5)
		{
			// RVA 0x71B5F0 keys both directory and data blocks with LE raw/packed sizes.
			Span<byte> key = stackalloc byte[16];
			BinaryPrimitives.WriteUInt64LittleEndian(key, (ulong)rawSize);
			BinaryPrimitives.WriteUInt64LittleEndian(key[8..], (ulong)packed.Length);
			MhyBundleCipher.Decrypt(packed, key);
			return base.Decode(packed, rawSize, 3);
		}
		if (compression == 6)
		{
			try
			{
				using Decompressor decompressor = new();
				byte[] decoded = new byte[rawSize];
				if (!decompressor.TryUnwrap(packed, decoded, out int written) || written != rawSize)
				{
					throw new InvalidDataException($"{Name}: invalid HYG Zstandard block length.");
				}
				return decoded;
			}
			catch (ZstdException error)
			{
				throw new InvalidDataException($"{Name}: invalid HYG Zstandard block.", error);
			}
		}
		return base.Decode(packed, rawSize, compression);
	}

	public override FileBase ReadEntry(GameArchiveEntry entry, Predicate<int>? readObjectData = null) =>
		HygTypeTrees.Apply(base.ReadEntry(entry, readObjectData), readObjectData);
}
