using AssetRipper.Import.GamePlugins;
using AssetRipper.Import.Structure.Assembly.Managers;
using AssetRipper.IO.Files;
using AssetRipper.Primitives;

namespace AssetRipper.GamePlugins.HYG;

/// <summary>Imports Petit Planet's concatenated encrypted bundles and native type layouts.</summary>
public sealed class HygGamePlugin : IGameImportPlugin
{
	public string Id => "HYG_xx_Windows_x.x.x";

	public GameImportSession Mount(IReadOnlyList<string> paths) => new Session(paths);

	private sealed class Session : GameImportSession
	{
		private readonly string? _root;
		public override UnityVersion Version => new(2022, 3, 43);
		public override IReadOnlyList<GameArchive> Archives { get; }

		public Session(IReadOnlyList<string> paths)
		{
			HashSet<string> archives = new(StringComparer.OrdinalIgnoreCase);
			foreach (string path in paths)
			{
				if (File.Exists(path) && Path.GetExtension(path).Equals(".blk", StringComparison.OrdinalIgnoreCase))
				{
					if (!IsBundle(path))
					{
						throw new InvalidDataException($"HYG file is not an encrypted AssetBundle: {path}");
					}
					archives.Add(Path.GetFullPath(path));
				}
				else if (Directory.Exists(path))
				{
					foreach (string file in Directory.EnumerateFiles(path, "*.blk", SearchOption.AllDirectories))
					{
						// Catalogs such as 0.blk share the extension but contain no Unity asset entries.
						if (IsBundle(file))
						{
							archives.Add(Path.GetFullPath(file));
						}
					}
				}
				else
				{
					throw new ArgumentException($"HYG import path is not a directory or .blk archive: {path}");
				}
			}
			if (archives.Count == 0)
			{
				throw new InvalidDataException("No HYG encrypted .blk AssetBundles were found.");
			}
			Archives = archives.Order(StringComparer.OrdinalIgnoreCase).Select(static path => (GameArchive)new HygArchive(path)).ToArray();
			DirectoryInfo? directory = new FileInfo(Archives[0].FilePath).Directory;
			while (directory is not null)
			{
				if (File.Exists(Path.Combine(directory.FullName, "GameAssembly.dll")))
				{
					_root = directory.FullName;
					break;
				}
				directory = directory.Parent;
			}
		}

		private static bool IsBundle(string path)
		{
			using Stream stream = File.OpenRead(path);
			Span<byte> signature = stackalloc byte[7];
			return stream.ReadAtLeast(signature, signature.Length, throwOnEndOfStream: false) == signature.Length
				&& signature.SequenceEqual(HygArchive.Signature);
		}

		public override IAssemblyManager CreateAssemblyManager()
		{
			if (_root is null)
			{
				return new BaseManager(static _ => { });
			}
			string metadata = Path.Combine(_root, "PetitPlanet_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
			if (!File.Exists(metadata))
			{
				throw new FileNotFoundException("HYG global-metadata.dat was not found.", metadata);
			}
			IL2CppManager manager = new(static _ => { });
			try
			{
				manager.Initialize(Path.Combine(_root, "GameAssembly.dll"), metadata, LocalFileSystem.Instance, "HYG_CN_Windows_1.0.0");
				return manager;
			}
			catch
			{
				manager.Dispose();
				throw;
			}
		}

		public override void Dispose()
		{
			foreach (GameArchive archive in Archives)
			{
				archive.Dispose();
			}
		}
	}
}
