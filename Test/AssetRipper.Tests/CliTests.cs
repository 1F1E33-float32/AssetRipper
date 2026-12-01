using System.Text;
using AssetRipper.Assets.Bundles;
using AssetRipper.Assets.Collections;
using AssetRipper.Assets.Generics;
using AssetRipper.Assets.IO.Writing;
using AssetRipper.CLI;
using AssetRipper.Import.GamePlugins;
using AssetRipper.Import.Structure.Assembly.Managers;
using AssetRipper.IO.Endian;
using AssetRipper.IO.Files.SerializedFiles;
using AssetRipper.IO.Files.SerializedFiles.Parser;
using AssetRipper.Primitives;
using AssetRipper.SourceGenerated.Classes.ClassID_0;
using AssetRipper.SourceGenerated.Classes.ClassID_142;
using AssetRipper.SourceGenerated.Classes.ClassID_28;
using AssetRipper.SourceGenerated.Classes.ClassID_49;
using AssetRipper.SourceGenerated.Enums;
using AssetRipper.SourceGenerated.Extensions;
using AssetRipper.SourceGenerated.Subclasses.AssetInfo;

namespace AssetRipper.Tests;

public class CliTests
{
	[Test]
	public async Task ListGamesIncludesStandardUnityAndInstalledPlugins()
	{
		IGameImportPlugin[] plugins = [new FakePlugin("GameAlpha"), new FakePlugin("GameBeta")];
		StringWriter stdout = new();
		StringWriter stderr = new();

		int exitCode = CliRunner.Run(["--mode", "list-games"], plugins, stdout, stderr);

		await Assert.That(exitCode).IsEqualTo(0);
		await Assert.That(stderr.ToString()).IsEqualTo("");
		string[] lines = stdout.ToString().Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
		await Assert.That(lines.SequenceEqual(["Standard Unity", "GameAlpha", "GameBeta"])).IsTrue();
	}

	[Test]
	public async Task ResolveGameDefaultsToStandardUnityAndMatchesPluginsCaseInsensitively()
	{
		FakePlugin alpha = new("ABC_CN_Windows_CBT1");
		IGameImportPlugin[] plugins = [alpha];

		await Assert.That(CliOptions.ResolveGame(null, plugins)).IsNull();
		await Assert.That(CliOptions.ResolveGame("", plugins)).IsNull();
		await Assert.That(CliOptions.ResolveGame("Standard Unity", plugins)).IsNull();
		await Assert.That(CliOptions.ResolveGame("standard", plugins)).IsNull();
		await Assert.That(CliOptions.ResolveGame("unity", plugins)).IsNull();
		await Assert.That(ReferenceEquals(CliOptions.ResolveGame("abc_cn_windows_cbt1", plugins), alpha)).IsTrue();
		await Assert.That(() => CliOptions.ResolveGame("NoSuchGame", plugins)).Throws<ArgumentException>();
	}

	[Test]
	public async Task ParseRejectsInvalidArgumentsAndRegex()
	{
		await Assert.That(() => CliOptions.Parse(["--mode", "unknown"])).Throws<ArgumentException>();
		await Assert.That(() => CliOptions.Parse(["--mode", "list-paths", "--input", "a"])).Throws<ArgumentException>();
		await Assert.That(() => CliOptions.Parse(["--mode", "export", "--input", "a", "--output", "b"])).Throws<ArgumentException>();
		await Assert
			.That(() => CliOptions.Parse(["--mode", "export", "--input", "a", "--output", "b", "--pattern", "[invalid"]))
			.Throws<ArgumentException>();
		await Assert
			.That(() => CliOptions.Parse(["--mode", "list-paths", "--input", "a", "--output", "b", "--threads", "0"]))
			.Throws<ArgumentException>();
	}

	[Test]
	public async Task StandardUnityListPathsAndRegexExportWorkEndToEnd()
	{
		string tempRoot = CreateTempDirectory();
		try
		{
			string inputDir = Path.Combine(tempRoot, "game");
			string subDir = Path.Combine(inputDir, "bundles");
			Directory.CreateDirectory(subDir);
			string serializedPath = Path.Combine(subDir, "pack.assets");
			File.WriteAllBytes(serializedPath, CreateStandardFixture());

			string listFile = Path.Combine(tempRoot, "paths.txt");
			StringWriter stdout = new();
			StringWriter stderr = new();

			int listExit = CliRunner.Run(["--mode", "list-paths", "--input", inputDir, "--output", listFile, "--skip-scripts"], [], stdout, stderr);
			await Assert.That(listExit).IsEqualTo(0);

			string[] lines = File.ReadAllLines(listFile);
			await Assert.That(lines.Contains("bundles/pack.assets/hero.png\tassets/image/hero.png")).IsTrue();
			await Assert.That(lines.Contains("bundles/pack.assets/readme.txt\tassets/text/readme.txt")).IsTrue();
			await Assert.That(lines.Any(static line => line.StartsWith("bundles/pack.assets/unmapped.txt\t", StringComparison.Ordinal))).IsTrue();

			StringWriter logicalOut = new();
			int logicalExit = CliRunner.Run(
				["list-paths", "-i", inputDir, "-o", "-", "--path-kind", "logical", "--game", "Standard Unity", "--skip-scripts"],
				[],
				logicalOut,
				stderr
			);
			await Assert.That(logicalExit).IsEqualTo(0);
			string[] logicalLines = logicalOut.ToString().Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
			await Assert.That(logicalLines.SequenceEqual(["assets/image/hero.png", "assets/text/readme.txt"])).IsTrue();

			string exportDir = Path.Combine(tempRoot, "exported");
			StringWriter exportOut = new();
			int exportExit = CliRunner.Run(
				[
					"--mode",
					"export",
					"--input",
					inputDir,
					"--output",
					exportDir,
					"--pattern",
					@"^assets/image/.*\.PNG$",
					"--ignore-case",
					"--skip-scripts",
				],
				[],
				exportOut,
				stderr
			);
			await Assert.That(exportExit).IsEqualTo(0);

			string exportedPng = Path.Combine(exportDir, "assets", "image", "hero.png");
			string unexportedTxt = Path.Combine(exportDir, "assets", "text", "readme.txt");
			await Assert.That(File.Exists(exportedPng)).IsTrue();
			await Assert.That(File.Exists(unexportedTxt)).IsFalse();
			byte[] pngBytes = File.ReadAllBytes(exportedPng);
			await Assert.That(pngBytes.Length > 8).IsTrue();
			await Assert.That(pngBytes.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })).IsTrue();

			string diskExportDir = Path.Combine(tempRoot, "exported_disk");
			int diskExportExit = CliRunner.Run(
				[
					"export",
					"-i",
					inputDir,
					"-o",
					diskExportDir,
					"-p",
					@"bundles/pack\.assets/unmapped\.txt$",
					"--path-kind",
					"disk",
					"--skip-scripts",
				],
				[],
				new StringWriter(),
				stderr
			);
			await Assert.That(diskExportExit).IsEqualTo(0);
			string exportedUnmapped = Path.Combine(diskExportDir, "bundles", "pack.assets", "unmapped.txt");
			await Assert.That(File.Exists(exportedUnmapped)).IsTrue();
			await Assert.That(File.ReadAllText(exportedUnmapped)).IsEqualTo("unmapped payload");
		}
		finally
		{
			Directory.Delete(tempRoot, true);
		}
	}

	[Test]
	public async Task MountedPluginListPathsAndRegexExportOnlyDecodeMatchedArchives()
	{
		string tempRoot = CreateTempDirectory();
		try
		{
			string inputDir = Path.Combine(tempRoot, "mounted_game");
			Directory.CreateDirectory(inputDir);

			byte[] firstData = CreateMountedSerializedFile("assets/text/hello.txt", "hello world");
			byte[] secondData = CreateMountedSerializedFile("assets/text/other.txt", "other payload");
			byte[] thirdData = CreateMountedSerializedFile("assets/text/hello.txt", "duplicate payload");
			byte[] rawResource = Encoding.UTF8.GetBytes("raw resource bytes");

			MemoryArchive first = new(
				Path.Combine(inputDir, "dir", "first.ab"),
				[new("CAB-111", firstData, true), new("extra.bin", rawResource, false)]
			);
			MemoryArchive second = new(Path.Combine(inputDir, "second.ab"), [new("CAB-222", secondData, true)]);
			MemoryArchive third = new(Path.Combine(inputDir, "third.ab"), [new("CAB-333", thirdData, true)]);

			FakePlugin plugin = new("MockGame_Test", () => new MemorySession([first, second, third]));
			string listFile = Path.Combine(tempRoot, "mounted_paths.txt");
			StringWriter stderr = new();

			int listExit = CliRunner.Run(
				["--mode", "list-paths", "--game", "MockGame_Test", "--input", inputDir, "--output", listFile, "--threads", "2"],
				[plugin],
				new StringWriter(),
				stderr
			);
			await Assert.That(listExit).IsEqualTo(0);

			string[] lines = File.ReadAllLines(listFile);
			await Assert.That(lines.Contains("dir/first.ab/CAB-111/hello.txt\tassets/text/hello.txt")).IsTrue();
			await Assert.That(lines.Contains("dir/first.ab/extra.bin\t")).IsTrue();
			await Assert.That(lines.Contains("second.ab/CAB-222/other.txt\tassets/text/other.txt")).IsTrue();
			await Assert.That(lines.Contains("third.ab/CAB-333/hello.txt\tassets/text/hello.txt")).IsTrue();

			first.ResetCounts();
			second.ResetCounts();
			third.ResetCounts();

			string exportDir = Path.Combine(tempRoot, "mounted_export");
			int exportExit = CliRunner.Run(
				[
					"--mode",
					"export",
					"--game",
					"mockgame_test",
					"--input",
					inputDir,
					"--output",
					exportDir,
					"--pattern",
					@"^assets/text/hello\.txt$",
					"--pattern",
					@"extra\.bin$",
					"--threads",
					"2",
				],
				[plugin],
				new StringWriter(),
				stderr
			);
			await Assert.That(exportExit).IsEqualTo(0);

			// Index opened every archive once; only matched archives (first and third) were opened again for export.
			await Assert.That(first.Opens).IsEqualTo(3); // 1 index + 1 serialized export + 1 raw resource export
			await Assert.That(second.Opens).IsEqualTo(1); // 1 index only, never opened for export
			await Assert.That(third.Opens).IsEqualTo(2); // 1 index + 1 serialized export
			await Assert.That(first.Releases).IsEqualTo(2);
			await Assert.That(second.Releases).IsEqualTo(1);
			await Assert.That(third.Releases).IsEqualTo(2);

			string firstExported = Path.Combine(exportDir, "assets", "text", "hello.txt");
			string duplicateExported = Path.Combine(exportDir, "assets", "text", "hello_1.txt");
			string resourceExported = Path.Combine(exportDir, "dir", "first.ab", "extra.bin");
			await Assert.That(File.Exists(firstExported)).IsTrue();
			await Assert.That(File.Exists(duplicateExported)).IsTrue();
			await Assert.That(File.Exists(resourceExported)).IsTrue();
			HashSet<string> exportedTexts = [File.ReadAllText(firstExported), File.ReadAllText(duplicateExported)];
			await Assert.That(exportedTexts.SetEquals(["hello world", "duplicate payload"])).IsTrue();
			await Assert.That(File.ReadAllText(resourceExported)).IsEqualTo("raw resource bytes");
		}
		finally
		{
			Directory.Delete(tempRoot, true);
		}
	}

	private static string CreateTempDirectory()
	{
		string path = Path.Combine(Path.GetTempPath(), "AssetRipper_CliTests_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(path);
		return path;
	}

	private static byte[] CreateStandardFixture()
	{
		UnityVersion version = new(2022, 3, 62);
		ProcessedAssetCollection collection = AssetCreator.CreateCollection(version);
		IAssetBundle bundle = collection.CreateAssetBundle();

		ITexture2D texture = collection.CreateTexture2D();
		texture.Name = "hero";
		texture.Width_C28 = 2;
		texture.Height_C28 = 2;
		texture.Format_C28E = TextureFormat.RGBA32;
		texture.MipCount_C28 = 1;
		texture.ImageCount_C28 = 1;
		texture.CompleteImageSize_C28_Int32 = 16;
		texture.ImageData_C28 = [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255];

		ITextAsset readme = collection.CreateTextAsset();
		readme.Name = "readme";
		readme.Script_C49 = "hello readme";

		ITextAsset unmapped = collection.CreateTextAsset();
		unmapped.Name = "unmapped";
		unmapped.Script_C49 = "unmapped payload";

		AddContainerPath(bundle, collection, "assets/image/hero.png", texture);
		AddContainerPath(bundle, collection, "assets/text/readme.txt", readme);

		SerializedFileBuilder builder = new()
		{
			Generation = FormatVersion.LargeFilesSupport,
			Version = version,
			EndianType = EndianType.LittleEndian,
		};
		SerializedType bundleType = new() { TypeID = 142, ScriptTypeIndex = -1 };
		SerializedType textureType = new() { TypeID = 28, ScriptTypeIndex = -1 };
		SerializedType textType = new() { TypeID = 49, ScriptTypeIndex = -1 };
		builder.Types.AddRange([bundleType, textureType, textType]);

		builder.Objects.Add(
			new ObjectInfo(bundleType)
			{
				FileID = bundle.PathID,
				SerializedTypeIndex = 0,
				ObjectData = WriteReleaseBytes(bundle, collection),
			}
		);
		builder.Objects.Add(
			new ObjectInfo(textureType)
			{
				FileID = texture.PathID,
				SerializedTypeIndex = 1,
				ObjectData = WriteReleaseBytes(texture, collection),
			}
		);
		builder.Objects.Add(
			new ObjectInfo(textType)
			{
				FileID = readme.PathID,
				SerializedTypeIndex = 2,
				ObjectData = WriteReleaseBytes(readme, collection),
			}
		);
		builder.Objects.Add(
			new ObjectInfo(textType)
			{
				FileID = unmapped.PathID,
				SerializedTypeIndex = 2,
				ObjectData = WriteReleaseBytes(unmapped, collection),
			}
		);

		using MemoryStream output = new();
		builder.Build().Write(output);
		return output.ToArray();
	}

	private static byte[] CreateMountedSerializedFile(string logicalPath, string content)
	{
		UnityVersion version = new(2022, 3, 62);
		ProcessedAssetCollection collection = AssetCreator.CreateCollection(version);
		IAssetBundle bundle = collection.CreateAssetBundle();
		ITextAsset text = collection.CreateTextAsset();
		text.Name = Path.GetFileNameWithoutExtension(logicalPath);
		text.Script_C49 = content;
		AddContainerPath(bundle, collection, logicalPath, text);

		SerializedFileBuilder builder = new()
		{
			Generation = FormatVersion.LargeFilesSupport,
			Version = version,
			EndianType = EndianType.LittleEndian,
		};
		SerializedType bundleType = new() { TypeID = 142, ScriptTypeIndex = -1 };
		SerializedType textType = new() { TypeID = 49, ScriptTypeIndex = -1 };
		builder.Types.AddRange([bundleType, textType]);
		builder.Objects.Add(
			new ObjectInfo(bundleType)
			{
				FileID = bundle.PathID,
				SerializedTypeIndex = 0,
				ObjectData = WriteReleaseBytes(bundle, collection),
			}
		);
		builder.Objects.Add(
			new ObjectInfo(textType)
			{
				FileID = text.PathID,
				SerializedTypeIndex = 1,
				ObjectData = WriteReleaseBytes(text, collection),
			}
		);
		using MemoryStream output = new();
		builder.Build().Write(output);
		return output.ToArray();
	}

	private static void AddContainerPath(IAssetBundle bundle, ProcessedAssetCollection collection, string path, IObject asset)
	{
		AccessPairBase<Utf8String, IAssetInfo> pair = bundle.Container.AddNew();
		pair.Key = path;
		pair.Value.Asset.SetAsset(collection, asset);
	}

	private static byte[] WriteReleaseBytes(Assets.IUnityObjectBase asset, AssetCollection collection)
	{
		using MemoryStream stream = new();
		using (AssetWriter writer = new(stream, collection))
		{
			asset.WriteRelease(writer);
		}
		return stream.ToArray();
	}

	private sealed record MemoryEntrySpec(string Name, byte[] Data, bool IsSerialized);

	private sealed class MemoryArchive : GameArchive
	{
		private readonly MemoryEntrySpec[] _specs;
		private int _opens;
		private int _releases;

		public override string FilePath { get; }
		public override string Name => Path.GetFileName(FilePath);
		public override IReadOnlyList<GameArchiveEntry> Entries { get; }
		public int Opens => Volatile.Read(ref _opens);
		public int Releases => Volatile.Read(ref _releases);

		public MemoryArchive(string filePath, MemoryEntrySpec[] specs)
		{
			FilePath = filePath;
			_specs = specs;
			Entries = specs.Select(static (spec, index) => new GameArchiveEntry(index, spec.Name, spec.Data.Length, spec.IsSerialized)).ToArray();
		}

		public void ResetCounts()
		{
			Interlocked.Exchange(ref _opens, 0);
			Interlocked.Exchange(ref _releases, 0);
		}

		public override Stream OpenEntry(GameArchiveEntry entry)
		{
			Interlocked.Increment(ref _opens);
			return new MemoryStream(_specs[entry.Index].Data, false);
		}

		public override void ReleaseCachedData() => Interlocked.Increment(ref _releases);

		public override void Dispose() { }
	}

	private sealed class MemorySession(IReadOnlyList<GameArchive> archives) : GameImportSession
	{
		public override UnityVersion Version => new(2022, 3, 62);
		public override IReadOnlyList<GameArchive> Archives => archives;

		public override IAssemblyManager CreateAssemblyManager() =>
			throw new InvalidOperationException("Script assemblies must not be loaded when no script assets are exported.");

		public override void Dispose() { }
	}

	private sealed class FakePlugin(string id, Func<GameImportSession>? mount = null) : IGameImportPlugin
	{
		public string Id => id;

		public GameImportSession Mount(IReadOnlyList<string> paths) =>
			mount is not null ? mount() : throw new NotSupportedException("Mount is not configured for this fake plugin.");
	}
}
