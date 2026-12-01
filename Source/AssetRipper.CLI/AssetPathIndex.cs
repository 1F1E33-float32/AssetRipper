using System.Text.RegularExpressions;
using AssetRipper.Assets;
using AssetRipper.Assets.Bundles;
using AssetRipper.Assets.Collections;
using AssetRipper.Assets.Generics;
using AssetRipper.Import.AssetCreation;
using AssetRipper.Import.GamePlugins;
using AssetRipper.Import.Logging;
using AssetRipper.Import.Structure.Assembly.Managers;
using AssetRipper.IO.Files;
using AssetRipper.IO.Files.ResourceFiles;
using AssetRipper.IO.Files.SerializedFiles;
using AssetRipper.IO.Files.SerializedFiles.Parser;
using AssetRipper.Primitives;
using AssetRipper.SourceGenerated.Classes.ClassID_117;
using AssetRipper.SourceGenerated.Classes.ClassID_142;
using AssetRipper.SourceGenerated.Classes.ClassID_147;
using AssetRipper.SourceGenerated.Classes.ClassID_187;
using AssetRipper.SourceGenerated.Classes.ClassID_188;
using AssetRipper.SourceGenerated.Classes.ClassID_28;
using AssetRipper.SourceGenerated.Classes.ClassID_329;
using AssetRipper.SourceGenerated.Classes.ClassID_43;
using AssetRipper.SourceGenerated.Classes.ClassID_83;
using AssetRipper.SourceGenerated.Extensions;
using AssetRipper.SourceGenerated.Subclasses.AssetInfo;
using AssetRipper.SourceGenerated.Subclasses.PPtr_Object;

namespace AssetRipper.CLI;

internal abstract record PathIndexEntry(string DiskPath, string? LogicalPath)
{
	public bool Matches(IReadOnlyList<Regex> patterns, PathKind matchKind)
	{
		foreach (Regex pattern in patterns)
		{
			bool matched = matchKind switch
			{
				PathKind.Disk => pattern.IsMatch(DiskPath),
				PathKind.Logical => LogicalPath is not null && pattern.IsMatch(LogicalPath),
				_ => pattern.IsMatch(DiskPath) || (LogicalPath is not null && pattern.IsMatch(LogicalPath)),
			};
			if (matched)
			{
				return true;
			}
		}
		return false;
	}

	public string? FormatLine(PathKind kind) =>
		kind switch
		{
			PathKind.Disk => DiskPath,
			PathKind.Logical => LogicalPath,
			_ => $"{DiskPath}\t{LogicalPath ?? ""}",
		};

	public string GetExportRelativePath(PathKind matchKind) => matchKind == PathKind.Disk ? DiskPath : (LogicalPath ?? DiskPath);
}

internal sealed record StandardPathIndexEntry(string DiskPath, string? LogicalPath, IUnityObjectBase? Asset, ResourceFile? Resource)
	: PathIndexEntry(DiskPath, LogicalPath);

internal sealed record MountedPathIndexEntry(
	string DiskPath,
	string? LogicalPath,
	GameArchive Archive,
	GameArchiveEntry Entry,
	long PathId,
	int ClassId
) : PathIndexEntry(DiskPath, LogicalPath);

internal sealed record PathIndexResult<T>(IReadOnlyList<T> Entries, int FailedCount)
	where T : PathIndexEntry;

internal static class AssetPathIndex
{
	public static PathIndexResult<StandardPathIndexEntry> IndexStandard(
		GameBundle gameBundle,
		IReadOnlyList<string> inputPaths,
		CancellationToken cancellationToken = default
	)
	{
		List<AssetCollection> allCollections = gameBundle.FetchAssetCollections().ToList();
		List<AssetCollection> collections = allCollections.Any(static c => c is SerializedAssetCollection)
			? allCollections.Where(static c => c is SerializedAssetCollection).ToList()
			: allCollections;
		Dictionary<IUnityObjectBase, HashSet<string>> logicalPaths = CollectLogicalPaths(collections, cancellationToken);
		List<StandardPathIndexEntry> entries = [];

		foreach (AssetCollection collection in collections)
		{
			cancellationToken.ThrowIfCancellationRequested();
			string containerPrefix = GetCollectionDiskPrefix(collection, inputPaths);
			foreach (IUnityObjectBase asset in collection)
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (logicalPaths.TryGetValue(asset, out HashSet<string>? paths))
				{
					foreach (string logicalPath in paths)
					{
						string leafName = GetLeafName(logicalPath);
						entries.Add(new(CombinePath(containerPrefix, leafName), logicalPath, asset, null));
					}
				}
				else
				{
					string leafName = AssetContentExporter.GetDefaultFileName(asset);
					entries.Add(new(CombinePath(containerPrefix, leafName), null, asset, null));
				}
			}
		}

		CollectUnboundResources(gameBundle, inputPaths, entries, cancellationToken);
		entries.Sort(CompareEntries);
		return new(entries, 0);
	}

	public static PathIndexResult<MountedPathIndexEntry> IndexMounted(
		GameImportSession session,
		IReadOnlyList<string> inputPaths,
		int maxDegreeOfParallelism,
		CancellationToken cancellationToken = default
	)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(maxDegreeOfParallelism, 1);

		List<MountedPathIndexEntry> entries = [];
		Dictionary<string, List<IndexedSerializedEntry>> entriesByName = new(StringComparer.OrdinalIgnoreCase);
		List<IndexedSerializedEntry> serializedEntries = [];
		List<(IndexedSerializedEntry Source, string Dependency, long PathId, string LogicalPath)> externalPaths = [];
		object gate = new();
		int failed = 0;

		ParallelOptions parallelOptions = new() { MaxDegreeOfParallelism = maxDegreeOfParallelism, CancellationToken = cancellationToken };

		Parallel.ForEach(
			session.Archives,
			parallelOptions,
			archive =>
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					HashSet<int> boundResources = [];
					foreach (GameArchiveEntry serializedEntry in archive.Entries.Where(static e => e.IsSerialized))
					{
						foreach (GameArchiveEntry resource in archive.GetResources(serializedEntry))
						{
							if (!resource.IsSerialized)
							{
								boundResources.Add(resource.Index);
							}
						}
					}

					foreach (GameArchiveEntry resourceEntry in archive.Entries)
					{
						if (!resourceEntry.IsSerialized && !boundResources.Contains(resourceEntry.Index))
						{
							string diskPath = GetArchiveEntryDiskPrefix(archive, resourceEntry, inputPaths);
							lock (gate)
							{
								entries.Add(new(diskPath, null, archive, resourceEntry, 0, 0));
							}
						}
					}

					using BaseManager manager = new(static _ => { });
					GameAssetFactory factory = new(manager);
					foreach (GameArchiveEntry entry in archive.Entries.Where(static e => e.IsSerialized))
					{
						cancellationToken.ThrowIfCancellationRequested();
						string entryPrefix = GetArchiveEntryDiskPrefix(archive, entry, inputPaths);
						IndexedSerializedEntry indexed = new(archive, entry, entryPrefix);
						lock (gate)
						{
							serializedEntries.Add(indexed);
							string fixedName = SpecialFileNames.FixFileIdentifier(entry.Name);
							if (!entriesByName.TryGetValue(fixedName, out List<IndexedSerializedEntry>? namedEntries))
							{
								namedEntries = [];
								entriesByName.Add(fixedName, namedEntries);
							}
							namedEntries.Add(indexed);
						}

						try
						{
							using FileBase file = archive.ReadEntry(entry, static classID => classID is 142 or 147);
							if (file is not SerializedFile serialized)
							{
								throw new InvalidDataException($"Expected a serialized file: {entry.Name}");
							}

							HashSet<(int FileId, long PathId, string Path)> seenPaths = [];
							SerializedFileBuilder builder = new()
							{
								Generation = serialized.Generation,
								Version = serialized.Version,
								Platform = serialized.Platform,
								EndianType = serialized.EndianType,
								HasTypeTree = serialized.HasTypeTree,
							};
							builder.Types.AddRange(serialized.Types);
							builder.RefTypes.AddRange(serialized.RefTypes);
							foreach (ObjectInfo item in serialized.Objects)
							{
								indexed.Objects.Add(item.FileID, item.TypeID);
								if (item.TypeID is 142 or 147)
								{
									builder.Objects.Add(item);
								}
							}

							using GameBundle temporaryBundle = new();
							SerializedAssetCollection collection = temporaryBundle.AddCollectionFromSerializedFile(
								builder.Build(),
								factory,
								session.Version
							);
							foreach (IUnityObjectBase asset in collection)
							{
								if (asset is IAssetBundle bundle)
								{
									foreach (AccessPairBase<Utf8String, IAssetInfo> pair in bundle.Container)
									{
										AddMappedPath(pair.Key.String, pair.Value.Asset);
									}
								}
								else if (asset is IResourceManager resourceManager)
								{
									foreach (AccessPairBase<Utf8String, IPPtr_Object> pair in resourceManager.Container)
									{
										AddMappedPath(pair.Key.String, pair.Value);
									}
								}
								else
								{
									throw new InvalidDataException($"Could not read resource paths from {entry.Name}, PathID {asset.PathID}.");
								}
							}

							void AddMappedPath(string rawPath, IPPtr_Object pointer)
							{
								string normalized = NormalizePath(rawPath);
								if (normalized.Length == 0 || pointer.PathID == 0 || !seenPaths.Add((pointer.FileID, pointer.PathID, normalized)))
								{
									return;
								}
								if (pointer.FileID == 0)
								{
									if (!indexed.Objects.TryGetValue(pointer.PathID, out int classId))
									{
										throw new InvalidDataException($"Resource path points to missing PathID {pointer.PathID}.");
									}
									AddMappedAsset(indexed, pointer.PathID, classId, normalized);
								}
								else
								{
									if (pointer.FileID < 1 || pointer.FileID > serialized.Dependencies.Length)
									{
										throw new InvalidDataException("Resource path dependency exceeds the serialized file dependency table.");
									}
									string dependency = serialized.Dependencies[pointer.FileID - 1].GetFilePath();
									lock (gate)
									{
										externalPaths.Add((indexed, dependency, pointer.PathID, normalized));
									}
								}
							}
						}
						catch (Exception error) when (error is not OperationCanceledException)
						{
							lock (gate)
							{
								failed++;
							}
							Logger.Error(LogCategory.Import, $"Failed to index resource paths: {archive.FilePath}/{entry.Name}", error);
						}
					}
				}
				catch (Exception error) when (error is not OperationCanceledException)
				{
					lock (gate)
					{
						failed++;
					}
					Logger.Error(LogCategory.Import, $"Failed to index archive: {archive.FilePath}", error);
				}
				finally
				{
					archive.ReleaseCachedData();
				}
			}
		);

		foreach ((IndexedSerializedEntry source, string dependency, long pathId, string logicalPath) in externalPaths)
		{
			cancellationToken.ThrowIfCancellationRequested();
			IndexedSerializedEntry? target = null;
			if (entriesByName.TryGetValue(dependency, out List<IndexedSerializedEntry>? candidates))
			{
				List<IndexedSerializedEntry> local = candidates.Where(c => ReferenceEquals(c.Archive, source.Archive)).ToList();
				target =
					local.Count == 1 ? local[0]
					: candidates.Count == 1 ? candidates[0]
					: null;
			}
			if (target is null)
			{
				failed++;
				Logger.Warning(LogCategory.Import, $"Could not resolve resource path {logicalPath}: {dependency}, PathID {pathId}.");
				continue;
			}
			int classId = target.Objects.GetValueOrDefault(pathId);
			AddMappedAsset(target, pathId, classId, logicalPath);
		}

		foreach (IndexedSerializedEntry indexed in serializedEntries)
		{
			cancellationToken.ThrowIfCancellationRequested();
			foreach ((long pathId, int classId) in indexed.Objects)
			{
				if (indexed.MappedPathIds.Contains(pathId))
				{
					continue;
				}
				string leafName = AssetContentExporter.GetUnmappedFileName(classId, pathId);
				entries.Add(new(CombinePath(indexed.DiskPrefix, leafName), null, indexed.Archive, indexed.Entry, pathId, classId));
			}
		}

		entries.Sort(CompareEntries);
		return new(entries, failed);

		void AddMappedAsset(IndexedSerializedEntry target, long pathId, int classId, string logicalPath)
		{
			string leafName = GetLeafName(logicalPath);
			string diskPath = CombinePath(target.DiskPrefix, leafName);
			lock (gate)
			{
				target.MappedPathIds.Add(pathId);
				entries.Add(new(diskPath, logicalPath, target.Archive, target.Entry, pathId, classId));
			}
		}
	}

	private static string NormalizePath(string? path) => string.Join('/', SplitSegments(path));

	internal static string[] SplitSegments(string? path) => (path ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);

	private static string GetRelativeDiskPath(string? filePath, IReadOnlyList<string> inputPaths)
	{
		if (string.IsNullOrWhiteSpace(filePath))
		{
			return "";
		}

		string fullPath;
		try
		{
			fullPath = Path.GetFullPath(filePath);
		}
		catch
		{
			return NormalizePath(filePath);
		}

		string? bestDirectory = null;
		foreach (string input in inputPaths)
		{
			if (!Directory.Exists(input))
			{
				continue;
			}
			string dirFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
			if (IsSubPathOf(fullPath, dirFull) && (bestDirectory is null || dirFull.Length > bestDirectory.Length))
			{
				bestDirectory = dirFull;
			}
		}

		if (bestDirectory is not null)
		{
			return NormalizePath(Path.GetRelativePath(bestDirectory, fullPath));
		}

		return NormalizePath(Path.GetFileName(fullPath));
	}

	private static bool IsSubPathOf(string fullPath, string directoryPath)
	{
		StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		if (!fullPath.StartsWith(directoryPath, comparison))
		{
			return false;
		}
		if (fullPath.Length == directoryPath.Length)
		{
			return true;
		}
		char separator = fullPath[directoryPath.Length];
		return separator == Path.DirectorySeparatorChar || separator == Path.AltDirectorySeparatorChar;
	}

	private static string GetCollectionDiskPrefix(AssetCollection collection, IReadOnlyList<string> inputPaths)
	{
		string collectionName = NormalizePath(collection.Name);
		if (!string.IsNullOrWhiteSpace(collection.FilePath))
		{
			string relativeFile = GetRelativeDiskPath(collection.FilePath, inputPaths);
			if (string.IsNullOrEmpty(relativeFile))
			{
				return collectionName;
			}
			if (collection.Bundle is not GameBundle)
			{
				return CombinePath(relativeFile, collectionName);
			}
			string fileName = Path.GetFileName(relativeFile);
			if (!string.IsNullOrEmpty(collectionName) && !fileName.Equals(collectionName, StringComparison.OrdinalIgnoreCase))
			{
				return CombinePath(relativeFile, collectionName);
			}
			return relativeFile;
		}

		List<string> chain = [];
		Bundle? current = collection.Bundle;
		while (current is not null && current is not GameBundle)
		{
			string bundleName = NormalizePath(current.Name);
			if (!string.IsNullOrEmpty(bundleName))
			{
				chain.Add(bundleName);
			}
			current = current.Parent;
		}
		chain.Reverse();
		if (!string.IsNullOrEmpty(collectionName))
		{
			chain.Add(collectionName);
		}
		return string.Join('/', chain);
	}

	private static string GetArchiveEntryDiskPrefix(GameArchive archive, GameArchiveEntry entry, IReadOnlyList<string> inputPaths)
	{
		string relativeArchive = GetRelativeDiskPath(archive.FilePath, inputPaths);
		if (string.IsNullOrEmpty(relativeArchive))
		{
			relativeArchive = NormalizePath(archive.Name);
		}
		string entryName = NormalizePath(entry.Name);
		string archiveFileName = Path.GetFileName(relativeArchive);
		if (string.IsNullOrEmpty(entryName) || archiveFileName.Equals(entryName, StringComparison.OrdinalIgnoreCase))
		{
			return relativeArchive;
		}
		return CombinePath(relativeArchive, entryName);
	}

	private static void CollectUnboundResources(
		Bundle bundle,
		IReadOnlyList<string> inputPaths,
		List<StandardPathIndexEntry> entries,
		CancellationToken cancellationToken
	)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (bundle.Resources.Count > 0)
		{
			HashSet<ResourceFile> boundResources = FindCompanionResources(bundle);
			foreach (ResourceFile resource in bundle.Resources)
			{
				if (boundResources.Contains(resource))
				{
					continue;
				}
				string diskPath = GetResourceDiskPath(bundle, resource, inputPaths);
				entries.Add(new(diskPath, null, null, resource));
			}
		}

		foreach (Bundle child in bundle.Bundles)
		{
			CollectUnboundResources(child, inputPaths, entries, cancellationToken);
		}
	}

	private static string GetResourceDiskPath(Bundle bundle, ResourceFile resource, IReadOnlyList<string> inputPaths)
	{
		string resourceName = NormalizePath(string.IsNullOrEmpty(resource.Name) ? resource.NameFixed : resource.Name);
		if (!string.IsNullOrWhiteSpace(resource.FilePath))
		{
			string relativeFile = GetRelativeDiskPath(resource.FilePath, inputPaths);
			if (bundle is not GameBundle)
			{
				return CombinePath(relativeFile, resourceName);
			}
			string fileName = Path.GetFileName(relativeFile);
			if (!string.IsNullOrEmpty(resourceName) && !fileName.Equals(resourceName, StringComparison.OrdinalIgnoreCase))
			{
				return CombinePath(relativeFile, resourceName);
			}
			return relativeFile;
		}

		List<string> chain = [];
		Bundle? current = bundle;
		while (current is not null && current is not GameBundle)
		{
			string bundleName = NormalizePath(current.Name);
			if (!string.IsNullOrEmpty(bundleName))
			{
				chain.Add(bundleName);
			}
			current = current.Parent;
		}
		chain.Reverse();
		if (!string.IsNullOrEmpty(resourceName))
		{
			chain.Add(resourceName);
		}
		return string.Join('/', chain);
	}

	private static HashSet<ResourceFile> FindCompanionResources(Bundle bundle)
	{
		HashSet<ResourceFile> bound = [];
		Dictionary<string, ResourceFile[]> resourcesByName = bundle
			.Resources.GroupBy(static r => r.NameFixed, StringComparer.Ordinal)
			.ToDictionary(static g => g.Key, static g => g.ToArray(), StringComparer.Ordinal);
		foreach (SerializedAssetCollection collection in bundle.Collections.OfType<SerializedAssetCollection>())
		{
			HashSet<string> names = new(StringComparer.Ordinal)
			{
				SpecialFileNames.FixFileIdentifier(collection.Name + ResourceFile.StreamingFileExtension),
				SpecialFileNames.FixFileIdentifier(collection.Name + ResourceFile.ResourceFileExtension),
			};
			foreach (IUnityObjectBase asset in collection)
			{
				string? streamPath = asset switch
				{
					ITexture2D texture => texture.StreamData_C28?.Path.String,
					ITexture3D texture => texture.StreamData?.Path.String,
					ITexture2DArray texture => texture.StreamData?.Path.String,
					ICubemapArray texture => texture.StreamData?.Path.String,
					IMesh mesh => mesh.StreamData?.Path.String,
					IAudioClip audio => audio.Resource?.Source.String,
					IVideoClip video => video.ExternalResources.Source.String,
					_ => null,
				};
				if (!string.IsNullOrEmpty(streamPath))
				{
					names.Add(SpecialFileNames.FixFileIdentifier(streamPath));
				}
			}
			foreach (string name in names)
			{
				if (resourcesByName.TryGetValue(name, out ResourceFile[]? matches) && matches.Length == 1)
				{
					bound.Add(matches[0]);
				}
			}
		}
		return bound;
	}

	private static Dictionary<IUnityObjectBase, HashSet<string>> CollectLogicalPaths(
		IReadOnlyList<AssetCollection> collections,
		CancellationToken cancellationToken
	)
	{
		Dictionary<IUnityObjectBase, HashSet<string>> paths = [];
		HashSet<AssetCollection> includedCollections = collections.ToHashSet();

		foreach (IUnityObjectBase owner in collections.SelectMany(static collection => collection))
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (owner is IAssetBundle bundle)
			{
				foreach (AccessPairBase<Utf8String, IAssetInfo> pair in bundle.Container)
				{
					AddPath(pair.Value.Asset.TryGetAsset(bundle.Collection), pair.Key.String);
				}
			}
			else if (owner is IResourceManager manager)
			{
				foreach (AccessPairBase<Utf8String, IPPtr_Object> pair in manager.Container)
				{
					AddPath(pair.Value.TryGetAsset(manager.Collection), pair.Key.String);
				}
			}
		}

		foreach (IUnityObjectBase asset in collections.SelectMany(static collection => collection))
		{
			if (!paths.ContainsKey(asset))
			{
				AddPath(asset, asset.OriginalPath);
			}
		}

		return paths;

		void AddPath(IUnityObjectBase? asset, string? path)
		{
			if (asset is null || !includedCollections.Contains(asset.Collection) || string.IsNullOrWhiteSpace(path))
			{
				return;
			}
			string normalized = NormalizePath(path);
			if (normalized.Length == 0)
			{
				return;
			}
			if (!paths.TryGetValue(asset, out HashSet<string>? assetPaths))
			{
				assetPaths = new(StringComparer.Ordinal);
				paths.Add(asset, assetPaths);
			}
			assetPaths.Add(normalized);
		}
	}

	private static string GetLeafName(string normalizedPath) => normalizedPath[(normalizedPath.LastIndexOf('/') + 1)..];

	private static string CombinePath(string prefix, string leaf) =>
		string.IsNullOrEmpty(prefix) ? leaf
		: string.IsNullOrEmpty(leaf) ? prefix
		: $"{prefix}/{leaf}";

	private static int CompareEntries(PathIndexEntry left, PathIndexEntry right)
	{
		int cmp = string.Compare(left.DiskPath, right.DiskPath, StringComparison.OrdinalIgnoreCase);
		if (cmp != 0)
		{
			return cmp;
		}
		cmp = string.Compare(left.DiskPath, right.DiskPath, StringComparison.Ordinal);
		if (cmp != 0)
		{
			return cmp;
		}
		cmp = string.Compare(left.LogicalPath, right.LogicalPath, StringComparison.OrdinalIgnoreCase);
		return cmp != 0 ? cmp : string.Compare(left.LogicalPath, right.LogicalPath, StringComparison.Ordinal);
	}

	private sealed record IndexedSerializedEntry(GameArchive Archive, GameArchiveEntry Entry, string DiskPrefix)
	{
		public Dictionary<long, int> Objects { get; } = [];
		public HashSet<long> MappedPathIds { get; } = [];
	}
}
