using System.Text;
using AssetRipper.Assets;
using AssetRipper.Assets.Bundles;
using AssetRipper.Assets.Collections;
using AssetRipper.Export.Configuration;
using AssetRipper.Export.UnityProjects;
using AssetRipper.Import.AssetCreation;
using AssetRipper.Import.Configuration;
using AssetRipper.Import.GamePlugins;
using AssetRipper.Import.Logging;
using AssetRipper.Import.Structure.Assembly.Managers;
using AssetRipper.Import.Structure.Assembly.Serializable;
using AssetRipper.IO.Files;
using AssetRipper.IO.Files.ResourceFiles;
using AssetRipper.IO.Files.SerializedFiles;
using AssetRipper.Processing;
using AssetRipper.SourceGenerated;
using AssetRipper.SourceGenerated.Classes.ClassID_114;

namespace AssetRipper.CLI;

internal static class CliRunner
{
	public static int Run(
		string[] args,
		IReadOnlyList<IGameImportPlugin> plugins,
		TextWriter stdout,
		TextWriter stderr,
		CancellationToken cancellationToken = default
	)
	{
		CliOptions options;
		try
		{
			options = CliOptions.Parse(args);
		}
		catch (ArgumentException ex)
		{
			stderr.WriteLine(ex.Message);
			return 2;
		}

		if (options.Mode == CliMode.Help)
		{
			stdout.WriteLine(CliOptions.UsageText);
			return 0;
		}

		if (options.Mode == CliMode.ListGames)
		{
			foreach (string game in CliOptions.GetSupportedGames(plugins))
			{
				stdout.WriteLine(game);
			}
			return 0;
		}

		try
		{
			IGameImportPlugin? plugin = CliOptions.ResolveGame(options.Game, plugins);
			ValidateInputs(options.Inputs);
			if (options.Mode == CliMode.Export && File.Exists(options.Output))
			{
				throw new ArgumentException($"Export output path is an existing file: {options.Output}");
			}

			return options.Mode switch
			{
				CliMode.ListPaths => RunListPaths(options, plugin, stdout, stderr, cancellationToken),
				CliMode.Export => RunExport(options, plugin, stdout, stderr, cancellationToken),
				_ => throw new InvalidOperationException($"Unsupported CLI mode: {options.Mode}"),
			};
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			stderr.WriteLine("Operation cancelled.");
			return 130;
		}
		catch (ArgumentException ex)
		{
			stderr.WriteLine(ex.Message);
			return 2;
		}
		catch (Exception ex)
		{
			stderr.WriteLine(ex.Message);
			Logger.Error(LogCategory.General, "CLI operation failed.", ex);
			return 2;
		}
	}

	private static void ValidateInputs(IReadOnlyList<string> inputs)
	{
		foreach (string input in inputs)
		{
			if (!Directory.Exists(input) && !File.Exists(input))
			{
				throw new ArgumentException($"Input does not exist: {input}");
			}
		}
	}

	private static int RunListPaths(
		CliOptions options,
		IGameImportPlugin? plugin,
		TextWriter stdout,
		TextWriter stderr,
		CancellationToken cancellationToken
	)
	{
		int failedCount;
		int writtenCount;
		if (plugin is not null)
		{
			using GameImportSession session = plugin.Mount(options.Inputs);
			PathIndexResult<MountedPathIndexEntry> indexed = AssetPathIndex.IndexMounted(session, options.Inputs, options.Threads, cancellationToken);
			failedCount = indexed.FailedCount;
			writtenCount = WritePathLines(indexed.Entries, options.PathKind, options.Output!, stdout, cancellationToken);
		}
		else
		{
			GameData gameData = LoadStandardUnity(options.Inputs, options.SkipScripts);
			try
			{
				PathIndexResult<StandardPathIndexEntry> indexed = AssetPathIndex.IndexStandard(
					gameData.GameBundle,
					options.Inputs,
					cancellationToken
				);
				failedCount = indexed.FailedCount;
				writtenCount = WritePathLines(indexed.Entries, options.PathKind, options.Output!, stdout, cancellationToken);
			}
			finally
			{
				gameData.GameBundle.Dispose();
				gameData.AssemblyManager.Dispose();
			}
		}

		if (options.Output != "-")
		{
			stdout.WriteLine($"Wrote {writtenCount} path(s) to {options.Output}.");
		}
		if (failedCount > 0)
		{
			stderr.WriteLine($"Completed with {failedCount} indexing error(s).");
			return 1;
		}
		return 0;
	}

	private static int RunExport(
		CliOptions options,
		IGameImportPlugin? plugin,
		TextWriter stdout,
		TextWriter stderr,
		CancellationToken cancellationToken
	)
	{
		string outputDirectory = options.Output!;
		Directory.CreateDirectory(outputDirectory);
		OutputPathAllocator allocator = new();
		int exported = 0;
		int failed = 0;

		if (plugin is not null)
		{
			using GameImportSession session = plugin.Mount(options.Inputs);
			PathIndexResult<MountedPathIndexEntry> indexed = AssetPathIndex.IndexMounted(session, options.Inputs, options.Threads, cancellationToken);
			failed += indexed.FailedCount;

			List<MountedPathIndexEntry> matched = indexed.Entries.Where(entry => entry.Matches(options.Patterns, options.PathKind)).ToList();
			if (matched.Count == 0)
			{
				stdout.WriteLine("Matched 0 asset(s). Exported 0 file(s).");
				return failed > 0 ? 1 : 0;
			}

			bool needsScripts =
				!options.SkipScripts
				&& matched.Any(static item => item.ClassId is (int)ClassIDType.MonoBehaviour or (int)ClassIDType.MonoScript or 0);
			using IAssemblyManager assemblyManager = CreateMountedAssemblyManager(session, !needsScripts);
			object assemblyGate = new();
			IGrouping<GameArchive, MountedPathIndexEntry>[] archiveGroups = matched.GroupBy(static item => item.Archive).ToArray();
			ParallelOptions parallelOptions = new() { MaxDegreeOfParallelism = options.Threads, CancellationToken = cancellationToken };

			Parallel.ForEach(
				archiveGroups,
				parallelOptions,
				archiveGroup =>
				{
					cancellationToken.ThrowIfCancellationRequested();
					GameArchive archive = archiveGroup.Key;
					try
					{
						using GameBundle archiveBundle = new();
						GameAssetFactory factory = new(assemblyManager);
						Dictionary<int, AssetCollection> loadedCollections = [];
						Dictionary<int, ResourceFile> loadedResources = [];

						foreach (IGrouping<GameArchiveEntry, MountedPathIndexEntry> entryGroup in archiveGroup.GroupBy(static item => item.Entry))
						{
							cancellationToken.ThrowIfCancellationRequested();
							GameArchiveEntry archiveEntry = entryGroup.Key;
							try
							{
								if (!archiveEntry.IsSerialized)
								{
									using FileBase rawFile = archive.ReadEntry(archiveEntry);
									if (rawFile is not ResourceFile resourceFile)
									{
										throw new InvalidDataException($"Expected a resource file: {archiveEntry.Name}");
									}
									foreach (MountedPathIndexEntry item in entryGroup)
									{
										cancellationToken.ThrowIfCancellationRequested();
										AssetContentExporter.ExportResource(
											resourceFile,
											outputDirectory,
											item.GetExportRelativePath(options.PathKind),
											allocator,
											LocalFileSystem.Instance
										);
										Interlocked.Increment(ref exported);
									}
									continue;
								}

								foreach (GameArchiveEntry companion in archive.GetResources(archiveEntry))
								{
									if (!loadedResources.ContainsKey(companion.Index))
									{
										FileBase companionFile = archive.ReadEntry(companion);
										if (companionFile is ResourceFile companionResource)
										{
											archiveBundle.AddResource(companionResource);
											loadedResources.Add(companion.Index, companionResource);
										}
										else
										{
											companionFile.Dispose();
										}
									}
								}

								if (!loadedCollections.TryGetValue(archiveEntry.Index, out AssetCollection? collection))
								{
									using FileBase serializedBase = archive.ReadEntry(archiveEntry);
									if (serializedBase is not SerializedFile serialized)
									{
										throw new InvalidDataException($"Expected a serialized file: {archiveEntry.Name}");
									}
									SerializedAssetCollection serializedCollection = archiveBundle.AddCollectionFromSerializedFile(
										serialized,
										factory,
										session.Version
									);
									serializedCollection.FilePath = serialized.FilePath;
									serializedCollection.InitializeDependencyList();
									collection = serializedCollection;
									loadedCollections.Add(archiveEntry.Index, collection);
								}

								foreach (MountedPathIndexEntry item in entryGroup)
								{
									cancellationToken.ThrowIfCancellationRequested();
									try
									{
										IUnityObjectBase asset =
											collection.TryGetAsset(item.PathId)
											?? throw new InvalidDataException($"Missing PathID {item.PathId} in {archiveEntry.Name}.");
										EnsureMonoBehaviourLoaded(asset, assemblyGate, !needsScripts, cancellationToken);
										AssetContentExporter.ExportAsset(
											asset,
											outputDirectory,
											item.GetExportRelativePath(options.PathKind),
											allocator,
											LocalFileSystem.Instance
										);
										Interlocked.Increment(ref exported);
									}
									catch (Exception ex) when (ex is not OperationCanceledException)
									{
										Interlocked.Increment(ref failed);
										Logger.Error(LogCategory.Export, $"Failed to export '{item.DiskPath}'.", ex);
									}
								}
							}
							catch (Exception ex) when (ex is not OperationCanceledException)
							{
								Interlocked.Increment(ref failed);
								Logger.Error(LogCategory.Export, $"Failed to read entry '{archive.FilePath}/{archiveEntry.Name}'.", ex);
							}
						}
					}
					finally
					{
						archive.ReleaseCachedData();
					}
				}
			);
		}
		else
		{
			GameData gameData = LoadStandardUnity(options.Inputs, options.SkipScripts);
			try
			{
				PathIndexResult<StandardPathIndexEntry> indexed = AssetPathIndex.IndexStandard(
					gameData.GameBundle,
					options.Inputs,
					cancellationToken
				);
				failed += indexed.FailedCount;
				List<StandardPathIndexEntry> matched = indexed.Entries.Where(entry => entry.Matches(options.Patterns, options.PathKind)).ToList();
				foreach (StandardPathIndexEntry item in matched)
				{
					cancellationToken.ThrowIfCancellationRequested();
					try
					{
						if (item.Asset is not null)
						{
							AssetContentExporter.ExportAsset(
								item.Asset,
								outputDirectory,
								item.GetExportRelativePath(options.PathKind),
								allocator,
								LocalFileSystem.Instance
							);
							exported++;
						}
						else if (item.Resource is not null)
						{
							AssetContentExporter.ExportResource(
								item.Resource,
								outputDirectory,
								item.GetExportRelativePath(options.PathKind),
								allocator,
								LocalFileSystem.Instance
							);
							exported++;
						}
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						failed++;
						Logger.Error(LogCategory.Export, $"Failed to export '{item.DiskPath}'.", ex);
					}
				}
			}
			finally
			{
				gameData.GameBundle.Dispose();
				gameData.AssemblyManager.Dispose();
			}
		}

		stdout.WriteLine($"Exported {exported} file(s) to {outputDirectory}.");
		if (failed > 0)
		{
			stderr.WriteLine($"Completed with {failed} error(s).");
			return 1;
		}
		return 0;
	}

	private static GameData LoadStandardUnity(IReadOnlyList<string> inputs, bool skipScripts)
	{
		FullConfiguration settings = new();
		if (skipScripts)
		{
			settings.ImportSettings.ScriptContentLevel = ScriptContentLevel.Level0;
		}
		ExportHandler handler = new(settings);
		return handler.LoadAndProcess(inputs, LocalFileSystem.Instance);
	}

	private static IAssemblyManager CreateMountedAssemblyManager(GameImportSession session, bool skipScripts)
	{
		if (skipScripts)
		{
			return new BaseManager(static _ => { });
		}
		try
		{
			return session.CreateAssemblyManager();
		}
		catch (Exception ex)
		{
			Logger.Warning(LogCategory.Import, $"Script metadata initialization failed; continuing without scripts: {ex.Message}");
			return new BaseManager(static _ => { });
		}
	}

	private static void EnsureMonoBehaviourLoaded(IUnityObjectBase asset, object assemblyGate, bool skipScripts, CancellationToken cancellationToken)
	{
		if (skipScripts || asset is not IMonoBehaviour { Structure: UnloadedStructure unloaded } behaviour || behaviour.ScriptP is null)
		{
			return;
		}
		lock (assemblyGate)
		{
			cancellationToken.ThrowIfCancellationRequested();
			_ = unloaded.LoadStructure();
		}
	}

	private static int WritePathLines<T>(
		IReadOnlyList<T> entries,
		PathKind kind,
		string outputPath,
		TextWriter stdout,
		CancellationToken cancellationToken
	)
		where T : PathIndexEntry
	{
		if (outputPath == "-")
		{
			return WriteLines(entries, kind, stdout, cancellationToken);
		}

		string? directory = Path.GetDirectoryName(outputPath);
		if (!string.IsNullOrEmpty(directory))
		{
			Directory.CreateDirectory(directory);
		}
		using StreamWriter writer = new(outputPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { NewLine = "\n" };
		return WriteLines(entries, kind, writer, cancellationToken);
	}

	private static int WriteLines<T>(IReadOnlyList<T> entries, PathKind kind, TextWriter writer, CancellationToken cancellationToken)
		where T : PathIndexEntry
	{
		int count = 0;
		foreach (T entry in entries)
		{
			cancellationToken.ThrowIfCancellationRequested();
			string? line = entry.FormatLine(kind);
			if (line is not null)
			{
				writer.WriteLine(line);
				count++;
			}
		}
		return count;
	}
}
