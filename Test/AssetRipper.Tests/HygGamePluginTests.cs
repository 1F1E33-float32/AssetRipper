using AssetRipper.GamePlugins.HYG;
using AssetRipper.Import.GamePlugins;

namespace AssetRipper.Tests;

public sealed class HygGamePluginTests
{
	// Synthetic HYG v0 bundle: bytes 0..95, split across LZ4, encrypted LZ4, and raw blocks.
	// The independently encoded header and directory exercise the native cipher's known output.
	private const string Bundle =
		"w5zDo8OKAAAAAAASNFZ4mrze8Gw/mxdyWthNKsikGbkR9zmmir63RjzUdJAJ6RWJYTHQAAAAAAAAAAAAAAAAAAJAGaojzG+xpAEbguWqTdFi2V5Gb/Gr23VLfjI3oU+wNcXUHSGIunXoKcxNbKpCzC2Zp9Rh++sgw9xhWHbUFyTTcyD7Ckim7hemAAAAAAAA8BEAAQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHwPBiKsZapLyg6YspILO7m4YrMQ9E3fNuMVPlr6bysS2fF5AQUJDREVGR0hJSktMTU5PUFFSU1RVVldYWVpbXF1eXw==";

	[Test]
	public async Task ReadsConcatenatedEncryptedBundlesAndKeepsResourcesSeparate()
	{
		string directory = Directory.CreateTempSubdirectory().FullName;
		try
		{
			string path = Path.Combine(directory, "test.blk");
			byte[] bundle = Convert.FromBase64String(Bundle);
			File.WriteAllBytes(path, [.. bundle, .. bundle]);
			File.WriteAllText(Path.Combine(directory, "0.blk"), "catalog");
			using GameImportSession session = new HygGamePlugin().Mount([directory, path]);
			GameArchive archive = session.Archives.Single();
			await Assert.That(archive.Entries.Count).IsEqualTo(4);
			foreach (GameArchiveEntry entry in archive.Entries.Where(static entry => entry.IsSerialized))
			{
				using Stream stream = archive.OpenEntry(entry);
				byte[] bytes = new byte[48];
				stream.ReadExactly(bytes);
				await Assert.That(bytes.SequenceEqual(Enumerable.Range(20, 48).Select(static value => (byte)value))).IsTrue();
				archive.ReleaseCachedData();
				_ = stream.Seek(-12, SeekOrigin.End);
				stream.ReadExactly(bytes.AsSpan(0, 12));
				await Assert.That(bytes.Take(12).SequenceEqual(Enumerable.Range(56, 12).Select(static value => (byte)value))).IsTrue();
				GameArchiveEntry resource = archive.GetResources(entry).Single();
				await Assert.That(resource.Index).IsEqualTo(entry.Index + 1);
				using Stream resourceStream = archive.OpenEntry(resource);
				resourceStream.ReadExactly(bytes.AsSpan(0, 12));
				await Assert.That(bytes.Take(12).SequenceEqual(Enumerable.Range(68, 12).Select(static value => (byte)value))).IsTrue();
			}
		}
		finally
		{
			Directory.Delete(directory, true);
		}
	}

	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task RejectsTruncatedBundlesAndInvalidNodeExtents(bool invalidNode)
	{
		string directory = Directory.CreateTempSubdirectory().FullName;
		try
		{
			string path = Path.Combine(directory, "test.blk");
			byte[] bundle = Convert.FromBase64String(Bundle);
			if (invalidNode)
			{
				// This encrypted directory byte moves the first node beyond the 96-byte payload.
				bundle[95] ^= 0x75;
			}
			File.WriteAllBytes(path, invalidNode ? bundle : bundle[..^1]);
			using GameImportSession session = new HygGamePlugin().Mount([path]);
			await Assert.That(() => session.Archives[0].Entries).Throws<InvalidDataException>();
		}
		finally
		{
			Directory.Delete(directory, true);
		}
	}

	[Test]
	public async Task DefersBlockDecodingUntilReadAndRejectsForeignEntries()
	{
		string directory = Directory.CreateTempSubdirectory().FullName;
		try
		{
			string path = Path.Combine(directory, "test.blk");
			byte[] bundle = Convert.FromBase64String(Bundle);
			bundle.AsSpan(144, 34).Clear();
			File.WriteAllBytes(path, bundle);
			using GameImportSession session = new HygGamePlugin().Mount([path]);
			GameArchive archive = session.Archives[0];
			GameArchiveEntry entry = archive.Entries[0];
			await Assert.That(() => archive.OpenEntry(entry with { Index = -1 })).Throws<ArgumentException>();
			await Assert.That(() => archive.GetResources(entry with { Length = 1 })).Throws<ArgumentException>();
			using Stream stream = archive.OpenEntry(entry);
			await Assert.That(() => stream.ReadByte()).Throws<InvalidDataException>();
			archive.Dispose();
			await Assert.That(() => archive.OpenEntry(entry)).Throws<ObjectDisposedException>();
		}
		finally
		{
			Directory.Delete(directory, true);
		}
	}

	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task ReadsZstandardBlocksAndRejectsCorruptFrames(bool corrupt)
	{
		string directory = Directory.CreateTempSubdirectory().FullName;
		try
		{
			string path = Path.Combine(directory, "test.blk");
			byte[] bundle = Convert.FromBase64String(
				"w5zDo8OKAAAAAAASNFZ4mrze8IYT5PFNYNYwKFfdmaol8c1R2miWaR15smYUfmFQls5yAAAAAAAAAAAAAAAAAHEyiADSS4bjdlSQPvaDAp+BFNnjnuAWcux2zU8z97yEEU0pdwAAAAAAAAAAAAAAACi1L/0gYAEDAAABAgMEBQYHCAkKCwwNDg8QERITFBUWFxgZGhscHR4fICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj9AQUJDREVGR0hJSktMTU5PUFFSU1RVVldYWVpbXF1eXw=="
			);
			if (corrupt)
			{
				bundle[112] = 0;
			}
			File.WriteAllBytes(path, bundle);
			using GameImportSession session = new HygGamePlugin().Mount([path]);
			GameArchive archive = session.Archives.Single();
			using Stream stream = archive.OpenEntry(archive.Entries.Single());
			if (corrupt)
			{
				await Assert.That(() => stream.ReadByte()).Throws<InvalidDataException>();
			}
			else
			{
				byte[] bytes = new byte[96];
				stream.ReadExactly(bytes);
				await Assert.That(bytes.SequenceEqual(Enumerable.Range(0, 96).Select(static value => (byte)value))).IsTrue();
			}
		}
		finally
		{
			Directory.Delete(directory, true);
		}
	}

	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task ReportsMissingOrInvalidNativeMetadata(bool invalidMetadata)
	{
		string directory = Directory.CreateTempSubdirectory().FullName;
		try
		{
			string path = Path.Combine(directory, "test.blk");
			File.WriteAllBytes(path, Convert.FromBase64String(Bundle));
			File.WriteAllBytes(Path.Combine(directory, "GameAssembly.dll"), []);
			if (invalidMetadata)
			{
				string metadataDirectory = Path.Combine(directory, "PetitPlanet_Data", "il2cpp_data", "Metadata");
				Directory.CreateDirectory(metadataDirectory);
				File.WriteAllBytes(Path.Combine(metadataDirectory, "global-metadata.dat"), "MHY\x01"u8.ToArray());
			}
			using GameImportSession session = new HygGamePlugin().Mount([path]);
			if (invalidMetadata)
			{
				await Assert.That(() => session.CreateAssemblyManager()).Throws<InvalidDataException>();
			}
			else
			{
				await Assert.That(() => session.CreateAssemblyManager()).Throws<FileNotFoundException>();
			}
		}
		finally
		{
			Directory.Delete(directory, true);
		}
	}

	[Test]
	public async Task RejectsUnknownVersionsAndSignatures()
	{
		string directory = Directory.CreateTempSubdirectory().FullName;
		try
		{
			string path = Path.Combine(directory, "test.blk");
			byte[] bundle = Convert.FromBase64String(Bundle);
			bundle[10] = 1;
			File.WriteAllBytes(path, bundle);
			using (GameImportSession session = new HygGamePlugin().Mount([path]))
			{
				await Assert.That(() => session.Archives[0].Entries).Throws<NotSupportedException>();
			}
			bundle[0] = 0;
			File.WriteAllBytes(path, bundle);
			await Assert.That(() => new HygGamePlugin().Mount([path])).Throws<InvalidDataException>();
		}
		finally
		{
			Directory.Delete(directory, true);
		}
	}
}
