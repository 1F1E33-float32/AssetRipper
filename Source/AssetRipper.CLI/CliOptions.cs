using System.Text.RegularExpressions;
using AssetRipper.Import.GamePlugins;

namespace AssetRipper.CLI;

internal enum CliMode
{
	Help,
	ListGames,
	ListPaths,
	Export,
}

internal enum PathKind
{
	Both,
	Disk,
	Logical,
}

internal sealed record CliOptions(
	CliMode Mode,
	IReadOnlyList<string> Inputs,
	string? Output,
	string? Game,
	IReadOnlyList<Regex> Patterns,
	PathKind PathKind,
	int Threads,
	bool SkipScripts
)
{
	public const string StandardUnityGame = "Standard Unity";

	public static int DefaultThreads => Math.Max(1, Environment.ProcessorCount / 2);

	public static string UsageText =>
		"""
			Usage:
			  AssetRipper.CLI --mode list-games
			  AssetRipper.CLI --mode list-paths --input <path> [--input <path> ...] --output <file|-> [--game <game>] [--path-kind both|disk|logical] [--threads <n>] [--skip-scripts]
			  AssetRipper.CLI --mode export --input <path> [--input <path> ...] --output <dir> --pattern <regex> [--pattern <regex> ...] [--game <game>] [--path-kind both|disk|logical] [--ignore-case] [--threads <n>] [--skip-scripts]

			Modes (also accepted as the first positional argument):
			  list-games              List all supported games, including Standard Unity.
			  list-paths              Write all asset paths to a text file (or '-' for stdout).
			                          In 'both' mode, each line is '<disk_path>\t<logical_path>'.
			  export                  Export assets whose disk or logical path matches any regex pattern.

			Options:
			  -m, --mode <mode>       Operation mode: list-games, list-paths, export.
			  -i, --input <path>      Input file or directory (repeatable).
			  -o, --output <path>     Output text file (for list-paths, '-' for stdout) or directory (for export).
			  -g, --game <game>       Game plugin ID or 'Standard Unity' (default: Standard Unity).
			  -p, --pattern <regex>   Regular expression to match asset paths (repeatable; alias: -r, --regex).
			      --path-kind <kind>  Path column / match scope: both (default), disk, logical (alias: --match-kind).
			      --ignore-case       Perform case-insensitive regex matching (alias: --icase).
			  -j, --threads <n>       Concurrency for archive indexing and export (default: CPU/2).
			      --skip-scripts      Skip loading script assemblies.
			  -h, --help              Show this help text.

			Exit codes:
			  0 = success, 1 = partial errors, 2 = invalid arguments or setup error, 130 = cancelled.
			""";

	public static IReadOnlyList<string> GetSupportedGames(IReadOnlyList<IGameImportPlugin> plugins) =>
		[StandardUnityGame, .. plugins.Select(static plugin => plugin.Id)];

	public static IGameImportPlugin? ResolveGame(string? game, IReadOnlyList<IGameImportPlugin> plugins)
	{
		if (string.IsNullOrWhiteSpace(game) || IsStandardUnity(game))
		{
			return null;
		}
		return plugins.SingleOrDefault(plugin => plugin.Id.Equals(game.Trim(), StringComparison.OrdinalIgnoreCase))
			?? throw new ArgumentException($"Unknown game: '{game}'. Run with '--mode list-games' to list supported games.");
	}

	public static bool IsStandardUnity(string game)
	{
		string trimmed = game.Trim();
		return trimmed.Equals(StandardUnityGame, StringComparison.OrdinalIgnoreCase)
			|| trimmed.Equals("StandardUnity", StringComparison.OrdinalIgnoreCase)
			|| trimmed.Equals("standard", StringComparison.OrdinalIgnoreCase)
			|| trimmed.Equals("unity", StringComparison.OrdinalIgnoreCase);
	}

	public static CliOptions Parse(string[] args)
	{
		if (args.Length == 0)
		{
			return new(CliMode.Help, [], null, null, [], PathKind.Both, DefaultThreads, false);
		}

		CliMode? mode = null;
		List<string> inputs = [];
		string? output = null;
		string? game = null;
		List<string> rawPatterns = [];
		PathKind pathKind = PathKind.Both;
		bool ignoreCase = false;
		int threads = DefaultThreads;
		bool skipScripts = false;

		int index = 0;
		if (!args[0].StartsWith('-'))
		{
			mode = ParseMode(args[0]);
			index = 1;
		}

		for (; index < args.Length; index++)
		{
			string arg = args[index];
			switch (arg)
			{
				case "-h" or "--help":
					return new(CliMode.Help, [], null, null, [], PathKind.Both, DefaultThreads, false);
				case "--list-games":
					SetMode(ref mode, CliMode.ListGames);
					break;
				case "-m" or "--mode":
					SetMode(ref mode, ParseMode(ReadValue(args, ref index, arg)));
					break;
				case "-i" or "--input":
					inputs.Add(Path.GetFullPath(ReadValue(args, ref index, arg)));
					break;
				case "-o" or "--output":
					output = ReadValue(args, ref index, arg);
					break;
				case "-g" or "--game":
					game = ReadValue(args, ref index, arg);
					break;
				case "-p" or "--pattern" or "-r" or "--regex":
					rawPatterns.Add(ReadValue(args, ref index, arg));
					break;
				case "--path-kind" or "--match-kind":
					pathKind = ParsePathKind(ReadValue(args, ref index, arg));
					break;
				case "--ignore-case" or "--icase":
					ignoreCase = true;
					break;
				case "-j" or "--threads":
					string threadText = ReadValue(args, ref index, arg);
					if (!int.TryParse(threadText, out threads) || threads <= 0)
					{
						throw new ArgumentException($"Invalid --threads value '{threadText}': must be a positive integer.");
					}
					break;
				case "--skip-scripts":
					skipScripts = true;
					break;
				default:
					throw new ArgumentException($"Unknown option: '{arg}'. Use --help for usage.");
			}
		}

		if (mode is null)
		{
			throw new ArgumentException("Missing --mode. Use 'list-games', 'list-paths', or 'export'.");
		}

		RegexOptions regexOptions = RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
		List<Regex> patterns = new(rawPatterns.Count);
		foreach (string rawPattern in rawPatterns)
		{
			try
			{
				patterns.Add(new Regex(rawPattern, regexOptions));
			}
			catch (ArgumentException ex)
			{
				throw new ArgumentException($"Invalid regular expression '{rawPattern}': {ex.Message}", ex);
			}
		}

		switch (mode.Value)
		{
			case CliMode.ListGames:
				break;
			case CliMode.ListPaths:
				if (inputs.Count == 0)
				{
					throw new ArgumentException("At least one --input path is required for 'list-paths'.");
				}
				if (string.IsNullOrWhiteSpace(output))
				{
					throw new ArgumentException("--output <file|-> is required for 'list-paths'.");
				}
				break;
			case CliMode.Export:
				if (inputs.Count == 0)
				{
					throw new ArgumentException("At least one --input path is required for 'export'.");
				}
				if (string.IsNullOrWhiteSpace(output))
				{
					throw new ArgumentException("--output <dir> is required for 'export'.");
				}
				if (patterns.Count == 0)
				{
					throw new ArgumentException("At least one --pattern <regex> is required for 'export'.");
				}
				break;
		}

		string? normalizedOutput =
			mode.Value == CliMode.ListPaths && output == "-" ? "-"
			: output is not null ? Path.GetFullPath(output)
			: null;
		return new(mode.Value, inputs, normalizedOutput, game, patterns, pathKind, threads, skipScripts);
	}

	private static void SetMode(ref CliMode? current, CliMode next)
	{
		if (current is not null && current != next)
		{
			throw new ArgumentException("Multiple conflicting modes were specified.");
		}
		current = next;
	}

	private static string ReadValue(string[] args, ref int index, string option)
	{
		if (index + 1 >= args.Length)
		{
			throw new ArgumentException($"Missing value for option '{option}'.");
		}
		return args[++index];
	}

	private static CliMode ParseMode(string value) =>
		value.Trim().ToLowerInvariant() switch
		{
			"list-games" or "games" => CliMode.ListGames,
			"list-paths" or "paths" or "list" => CliMode.ListPaths,
			"export" => CliMode.Export,
			_ => throw new ArgumentException($"Unknown mode '{value}'. Expected 'list-games', 'list-paths', or 'export'."),
		};

	private static PathKind ParsePathKind(string value) =>
		value.Trim().ToLowerInvariant() switch
		{
			"both" or "all" => PathKind.Both,
			"disk" => PathKind.Disk,
			"logical" or "internal" => PathKind.Logical,
			_ => throw new ArgumentException($"Unknown --path-kind '{value}'. Expected 'both', 'disk', or 'logical'."),
		};
}
