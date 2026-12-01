using System.Text;
using AssetRipper.Il2CppInspector.Plugins;
using AssetRipper.Import.GamePlugins;
using AssetRipper.Import.Logging;

namespace AssetRipper.CLI;

internal static class Program
{
	public static int Main(string[] args)
	{
		PluginAssemblyLoader.Initialize();
		Console.OutputEncoding = Encoding.UTF8;

		Logger.Add(new ConsoleErrorLogger(Console.Error));
		using CancellationTokenSource cancellation = new();
		ConsoleCancelEventHandler onCancel = (_, e) =>
		{
			e.Cancel = true;
			cancellation.Cancel();
		};
		Console.CancelKeyPress += onCancel;
		try
		{
			return CliRunner.Run(args, GameImportPlugins.Installed, Console.Out, Console.Error, cancellation.Token);
		}
		finally
		{
			Console.CancelKeyPress -= onCancel;
		}
	}

	private sealed class ConsoleErrorLogger(TextWriter writer) : ILogger
	{
		public void Log(LogType type, LogCategory category, string message)
		{
			if (type is not (LogType.Warning or LogType.Error))
			{
				return;
			}
			writer.WriteLine($"[{type}] {category}: {message}");
		}

		public void BlankLine(int numLines) { }
	}
}
