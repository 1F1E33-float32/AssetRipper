namespace AssetRipper.Il2CppInspector;

// Carries cancellation across deep readers without threading a token through every legacy helper.
internal sealed class AnalysisLog : IDisposable
{
	private static readonly AsyncLocal<CancellationToken> Cancellation = new();
	private readonly CancellationToken _previousCancellation;

	internal AnalysisLog(CancellationToken cancellationToken)
	{
		_previousCancellation = Cancellation.Value;
		Cancellation.Value = cancellationToken;
	}

	internal static void CheckCancellation() => Cancellation.Value.ThrowIfCancellationRequested();

	public void Dispose() => Cancellation.Value = _previousCancellation;
}
