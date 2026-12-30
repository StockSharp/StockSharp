namespace StockSharp.Tests;

[TestClass]
public class HistoryEmulationConnectorTests : BaseTestClass
{
	private sealed class ReplayConnector() : HistoryEmulationConnector(new CollectionSecurityProvider([]))
	{
		public ValueTask EndReplayAsync(Exception error, CancellationToken cancellationToken)
			=> OnProcessMessage(new EmulationStateMessage { State = ChannelStates.Stopping, Error = error }, cancellationToken);

		public ValueTask CompleteDisconnectAsync(CancellationToken cancellationToken)
			=> OnDisconnectedAsync(cancellationToken);
	}

	[TestMethod]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task DuplicateEndKeepsTheOriginalFailureAndRestartClearsIt()
	{
		using var connector = new ReplayConnector();
		using var history = connector.HistoryMessageAdapter;
		connector.EmulationAdapter.OwnInnerAdapter = false;
		var failure = new InvalidOperationException("The last subscription failed");
		var states = new List<ChannelStates>();
		connector.StateChanged2 += states.Add;

		await connector.StartAsync(CancellationToken);
		await connector.EndReplayAsync(failure, CancellationToken);
		await connector.EndReplayAsync(null, CancellationToken);
		await connector.CompleteDisconnectAsync(CancellationToken);
		AreSame(failure, connector.StopError);
		IsFalse(connector.IsFinished);

		await connector.StartAsync(CancellationToken);
		IsNull(connector.StopError);
		IsFalse(connector.IsFinished);
		await connector.EndReplayAsync(null, CancellationToken);
		await connector.CompleteDisconnectAsync(CancellationToken);
		IsTrue(connector.IsFinished);
		AreEqual(2, states.Count(s => s == ChannelStates.Stopped));
	}

	[TestMethod]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task LateSuspendPreservesTheReplayFailure()
	{
		using var connector = new ReplayConnector();
		using var history = connector.HistoryMessageAdapter;
		connector.EmulationAdapter.OwnInnerAdapter = false;
		var failure = new InvalidOperationException("Order registration failed");
		var states = new List<ChannelStates>();
		connector.StateChanged2 += states.Add;

		await connector.StartAsync(CancellationToken);
		await connector.EndReplayAsync(failure, CancellationToken);
		AreEqual(ChannelStates.Stopping, connector.State);
		await connector.SuspendAsync(CancellationToken);
		await connector.CompleteDisconnectAsync(CancellationToken);
		await connector.SuspendAsync(CancellationToken);

		AreSame(failure, connector.StopError);
		IsFalse(connector.IsFinished);
		IsTrue(states.SequenceEqual([ChannelStates.Starting, ChannelStates.Started, ChannelStates.Stopping, ChannelStates.Stopped]));
	}

	[TestMethod]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task SuspendAndResumeBeforeReplayFinishes()
	{
		using var connector = new ReplayConnector();
		using var history = connector.HistoryMessageAdapter;
		connector.EmulationAdapter.OwnInnerAdapter = false;

		await connector.StartAsync(CancellationToken);
		await connector.SuspendAsync(CancellationToken);
		AreEqual(ChannelStates.Suspended, connector.State);
		await connector.StartAsync(CancellationToken);
		AreEqual(ChannelStates.Started, connector.State);

		await connector.EndReplayAsync(null, CancellationToken);
		await connector.CompleteDisconnectAsync(CancellationToken);
		await connector.SuspendAsync(CancellationToken);
		AreEqual(ChannelStates.Stopped, connector.State);
		IsTrue(connector.IsFinished);
		IsNull(connector.StopError);
	}
}
