namespace StockSharp.Tests;

using StockSharp.Algo.PnL;
using StockSharp.Algo.PositionManagement;
using StockSharp.Algo.Risk;
using StockSharp.Algo.Statistics;

[TestClass]
public class StrategyDecomposedTests : BaseTestClass
{
	[TestMethod]
	public void MarketDataProviderReadsLevel1FromTheCurrentStrategyConnector()
	{
		using var strategy = new Strategy();
		IMarketDataProvider provider = strategy;
		var security = Helper.CreateSecurity();

		IConnector Source(decimal price)
		{
			var connector = new Mock<IConnector>();
			connector.Setup(c => c.GetSecurityValue(security, Level1Fields.TheorPrice)).Returns(price);
			connector.Setup(c => c.GetLevel1Fields(security)).Returns([Level1Fields.TheorPrice]);
			return connector.Object;
		}

		provider.GetSecurityValue(security, Level1Fields.TheorPrice).AssertNull();
		strategy.Connector = Source(5700m);
		provider.GetSecurityValue<decimal?>(security, Level1Fields.TheorPrice).AssertEqual(5700m);
		provider.GetLevel1Fields(security).Single().AssertEqual(Level1Fields.TheorPrice);
		strategy.Connector = Source(5730m);
		provider.GetSecurityValue<decimal?>(security, Level1Fields.TheorPrice).AssertEqual(5730m);
		strategy.Connector = null;
		provider.GetSecurityValue(security, Level1Fields.TheorPrice).AssertNull();
		provider.GetLevel1Fields(security).Any().AssertFalse();
	}

	#region FakeHost

	private class FakeHost : IStrategyHost
	{
		private long _nextId = 1000;

		public DateTime CurrentTime { get; set; } = DateTime.UtcNow;

		public string StrategyId { get; set; } = "test";

		public bool HasPositions { get; set; }

		public bool CanRefreshPnL(DateTime time) => true;

		public List<Message> SentMessages { get; } = [];

		public void SendOutMessage(Message message) => SentMessages.Add(message);

		public ValueTask SendOutMessageAsync(Message message, CancellationToken cancellationToken)
		{
			SentMessages.Add(message);
			return default;
		}

		public long GetNextTransactionId() => Interlocked.Increment(ref _nextId);
	}

	private sealed class ThrowOnStartStrategy : Strategy
	{
		public Exception StartError { get; } = new InvalidOperationException("start failed");

		protected override void OnStarted2(DateTime time)
			=> throw StartError;
	}

	private sealed class AwaitableStateStrategy : Strategy
	{
		public TaskCompletionSource HookEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public TaskCompletionSource HookRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		protected override async ValueTask OnStateChangedAsync(ProcessStates state, CancellationToken cancellationToken)
		{
			await base.OnStateChangedAsync(state, cancellationToken);

			if (state != ProcessStates.Started)
				return;

			HookEntered.TrySetResult();
			await HookRelease.Task.WaitAsync(cancellationToken);
		}
	}

	private sealed class SelfStoppingStrategy : Strategy
	{
		public void AskToStop() => RequestStop();

		public void AskToStop(Exception error) => RequestStop(error);

		public string WhyItCannotTrade()
		{
			CanTrade(Security, Portfolio, Sides.Buy, 1, out var reason);
			return reason;
		}
	}

	private sealed class ExposedConnector : Connector
	{
		public ValueTask ProcessOutAsync(Message message, CancellationToken cancellationToken)
			=> OnProcessMessage(message, cancellationToken);
	}

	#endregion

	#region StrategyEngine tests

	[TestMethod]
	public void Strategy_StopWithError_UsesCanonicalErrorPipeline()
	{
		var strategy = new Strategy();
		var error = new InvalidOperationException("stop failed");
		var reportedErrors = new List<Exception>();

		strategy.Error += (_, reportedError) => reportedErrors.Add(reportedError);

#pragma warning disable CS0618 // The synchronous compatibility overload is the subject of this test.
		strategy.Stop(error);
#pragma warning restore CS0618

		reportedErrors.Count.AreEqual(1);
		reportedErrors[0].AssertSame(error);
		strategy.LastError.AssertSame(error);
	}

	[TestMethod]
	public async Task Strategy_StopAsyncWithNullError_ThrowsArgumentNullException()
	{
		var strategy = new Strategy();

		await ThrowsExactlyAsync<ArgumentNullException>(async () =>
			await strategy.StopAsync(null));
	}

	[TestMethod]
	public async Task Strategy_StartHookError_IsReportedOnce()
	{
		var strategy = new ThrowOnStartStrategy
		{
			Connector = CreateMockConnector().Object,
		};
		var reportedErrors = new List<Exception>();

		strategy.Error += (_, reportedError) => reportedErrors.Add(reportedError);

		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);

		reportedErrors.Count.AreEqual(1);
		reportedErrors[0].AssertSame(strategy.StartError);
		strategy.LastError.AssertSame(strategy.StartError);
	}

	[TestMethod]
	public async Task Strategy_OnNewMessage_AwaitsAsyncStateHook()
	{
		var strategy = new AwaitableStateStrategy
		{
			Connector = CreateMockConnector().Object,
		};
		var engineStateChanged = 0;
		var strategyStateChanged = 0;

		strategy.Engine.StateChanged += _ => engineStateChanged++;
		strategy.ProcessStateChanged += _ => strategyStateChanged++;

		var transition = strategy
			.OnNewMessage(
				new StrategyEngine.StrategyStateMessage(strategy.Id.To<string>(), ProcessStates.Started),
				CancellationToken)
			.AsTask();

		await strategy.HookEntered.Task.WaitAsync(CancellationToken);

		IsFalse(transition.IsCompleted);
		engineStateChanged.AreEqual(0);
		strategyStateChanged.AreEqual(0);

		strategy.HookRelease.TrySetResult();
		await transition;

		engineStateChanged.AreEqual(1);
		strategyStateChanged.AreEqual(1);
	}

	/// <summary>
	/// A strategy on a connector that hands every outgoing message straight back to it, the way the
	/// message loop of a connector does.
	/// </summary>
	private static SelfStoppingStrategy CreateSelfStoppingStrategy()
	{
		var strategy = new SelfStoppingStrategy
		{
			Security = CreateSecurity(),
			Portfolio = CreatePortfolio(),
		};

		var connector = CreateMockConnector();
		connector
			.Setup(c => c.SendOutMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()))
			.Returns((Message message, CancellationToken token) => strategy.OnNewMessage(message, token));

		strategy.Connector = connector.Object;

		return strategy;
	}

	private static TimeMessage NextConnectorMessage() => new() { ServerTime = DateTime.UtcNow };

	[TestMethod]
	[DataRow(null, 100000)]
	[DataRow(80000, 80000)]
	[DataRow(0, 0)]
	public async Task Strategy_SeedsStatisticsFromOpeningEquity(int? current, int expected)
	{
		using var strategy = CreateSelfStoppingStrategy();
		strategy.Portfolio.BeginValue = 100000m;
		strategy.Portfolio.CurrentValue = current;
		await strategy.StartAsync(CancellationToken);

		var parameter = strategy.StatisticManager.Parameters.OfType<NetProfitPercentParameter>().Single();
		AreEqual((decimal)expected, parameter.BeginValue);
		await strategy.StopAsync(CancellationToken);
	}

	[TestMethod]
	public async Task Strategy_StopPublishesTheFinalMarkBeforeStopped()
	{
		using var strategy = CreateSelfStoppingStrategy();
		var pnl = new ScriptedPnLManager();
		strategy.PnLManager = pnl;
		strategy.UnrealizedPnLInterval = TimeSpan.FromDays(30);
		await strategy.StartAsync(CancellationToken);

		decimal? last = null, atStop = null;
		strategy.PnLReceived2 += (_, _, _, realized, unrealized, _) => last = realized + unrealized;
		strategy.ProcessStateChanged += s =>
		{
			if (s.ProcessState == ProcessStates.Stopped)
				atStop = last;
		};

		pnl.RealizedPnL = 100m;
		pnl.UnrealizedPnL = -12.5m;
		await strategy.StopAsync(CancellationToken);

		AreEqual(87.5m, atStop);
		AreEqual(87.5m, strategy.StatisticManager.Parameters.OfType<NetProfitParameter>().Single().Value);
	}

	/// <summary>
	/// A strategy is stopped by <see cref="Strategy.StopAsync(CancellationToken)"/>, which has to be awaited.
	/// The handlers of market data and orders are synchronous and cannot await it, so they ask for the stop
	/// instead: the request returns at once and the strategy carries it out when the connector hands it
	/// the next message.
	/// </summary>
	[TestMethod]
	public async Task Strategy_RequestStop_IsCarriedOutWithTheNextConnectorMessage()
	{
		var strategy = CreateSelfStoppingStrategy();

		await strategy.StartAsync(CancellationToken);
		strategy.ProcessState.AssertEqual(ProcessStates.Started);

		strategy.AskToStop();

		strategy.ProcessState.AssertEqual(ProcessStates.Started, "the request does not wait, so it cannot have stopped the strategy yet");

		await strategy.OnNewMessage(NextConnectorMessage(), CancellationToken);

		strategy.ProcessState.AssertEqual(ProcessStates.Stopped, "the strategy has to stop when it handles the next message");
	}

	[TestMethod]
	public async Task Strategy_RequestStop_RefusesNewOrdersAtOnce()
	{
		var strategy = CreateSelfStoppingStrategy();

		await strategy.StartAsync(CancellationToken);

		strategy.AskToStop();

		strategy.WhyItCannotTrade().AssertEqual("Strategy is stopping.",
			"orders have to be refused from the request on, not from the moment the stop is carried out");
	}

	[TestMethod]
	public async Task Strategy_RequestStop_ReportsTheErrorThatCausedIt()
	{
		var strategy = CreateSelfStoppingStrategy();
		var reported = new List<Exception>();
		strategy.Error += (_, error) => reported.Add(error);

		await strategy.StartAsync(CancellationToken);

		var cause = new InvalidOperationException("the handler cannot go on");
		strategy.AskToStop(cause);

		reported.Count.AssertEqual(1, "the error has to be reported when the stop is asked for");
		reported[0].AssertSame(cause);
		strategy.LastError.AssertSame(cause);
		strategy.ProcessState.AssertEqual(ProcessStates.Started);

		await strategy.OnNewMessage(NextConnectorMessage(), CancellationToken);

		strategy.ProcessState.AssertEqual(ProcessStates.Stopped);
		reported.Count.AssertEqual(1, "carrying the stop out must not report the error again");
	}

	[TestMethod]
	public async Task Strategy_RequestStop_IsCarriedOutOnce()
	{
		var strategy = CreateSelfStoppingStrategy();
		var states = new List<ProcessStates>();
		strategy.ProcessStateChanged += _ => states.Add(strategy.ProcessState);

		await strategy.StartAsync(CancellationToken);

		strategy.AskToStop();
		strategy.AskToStop();

		await strategy.OnNewMessage(NextConnectorMessage(), CancellationToken);
		await strategy.OnNewMessage(NextConnectorMessage(), CancellationToken);

		states.Count(s => s == ProcessStates.Stopping).AssertEqual(1, "two requests are one stop");
		strategy.ProcessState.AssertEqual(ProcessStates.Stopped);
	}

	[TestMethod]
	public async Task Strategy_RequestStop_LeftFromAPreviousRun_DoesNotStopTheNextOne()
	{
		var strategy = CreateSelfStoppingStrategy();

		await strategy.StartAsync(CancellationToken);
		strategy.AskToStop();

		// the engine is told to stop directly, so no message of the connector has carried the request out
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopping), CancellationToken);
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopped), CancellationToken);
		strategy.ProcessState.AssertEqual(ProcessStates.Stopped);

		var states = new List<ProcessStates>();
		strategy.ProcessStateChanged += _ => states.Add(strategy.ProcessState);

		await strategy.StartAsync(CancellationToken);
		await strategy.OnNewMessage(NextConnectorMessage(), CancellationToken);

		strategy.ProcessState.AssertEqual(ProcessStates.Started, "a request made in the previous run must not reach the next one");
		strategy.WhyItCannotTrade().AssertNotEqual("Strategy is stopping.", "the new run is not stopping");
		states.ToArray().AssertEqual(new[] { ProcessStates.Started }, "the new run must only have started");
	}

	[TestMethod]
	public async Task Strategy_RequestStop_OnAStoppedStrategy_DoesNothing()
	{
		var strategy = CreateSelfStoppingStrategy();

		strategy.AskToStop();

		strategy.WhyItCannotTrade().AssertNotEqual("Strategy is stopping.", "a strategy that is not running has no stop to wait for");

		await strategy.StartAsync(CancellationToken);
		await strategy.OnNewMessage(NextConnectorMessage(), CancellationToken);

		strategy.ProcessState.AssertEqual(ProcessStates.Started, "there was nothing to stop when the request was made");
	}

	[TestMethod]
	public async Task StrategyEngine_RequestStart_SendsStartedMessage()
	{
		var host = new FakeHost();
		var pnl = new PnLManager();
		var engine = new StrategyEngine(host, pnl);

		await engine.RequestStartAsync(default);

		host.SentMessages.Count.AreEqual(1);
		var msg = host.SentMessages[0] as StrategyEngine.StrategyStateMessage;
		IsNotNull(msg);
		msg.StrategyId.AreEqual(host.StrategyId);
		msg.RequestedState.AreEqual(ProcessStates.Started);
	}

	[TestMethod]
	public async Task StrategyEngine_StateMessages_AreScopedToOriginatingStrategy()
	{
		var firstHost = new FakeHost { StrategyId = "first" };
		var secondHost = new FakeHost { StrategyId = "second" };
		var first = new StrategyEngine(firstHost, new PnLManager());
		var second = new StrategyEngine(secondHost, new PnLManager());

		await first.RequestStartAsync(default);

		var message = firstHost.SentMessages.Single() as StrategyEngine.StrategyStateMessage;
		IsNotNull(message);
		message.StrategyId.AreEqual(firstHost.StrategyId);

		await first.OnMessageAsync(message, CancellationToken);
		await second.OnMessageAsync(message, CancellationToken);

		first.ProcessState.AreEqual(ProcessStates.Started);
		second.ProcessState.AreEqual(ProcessStates.Stopped);

		message.LocalTime = DateTime.UtcNow;
		var clone = message.Clone() as StrategyEngine.StrategyStateMessage;
		IsNotNull(clone);
		clone.StrategyId.AreEqual(message.StrategyId);
		clone.RequestedState.AreEqual(message.RequestedState);
		clone.LocalTime.AreEqual(message.LocalTime);
	}

	[TestMethod]
	public async Task Connector_StateMessage_AwaitsEveryStrategyHandler()
	{
		using var connector = new ExposedConnector();
		using var owner = new AwaitableStateStrategy { Connector = connector };
		using var foreign = new Strategy { Connector = connector };

		await connector.ProcessOutAsync(
			new StrategyEngine.StrategyStateMessage(ProcessStates.Started),
			CancellationToken);
		owner.ProcessState.AreEqual(ProcessStates.Stopped);
		foreign.ProcessState.AreEqual(ProcessStates.Stopped);

		var message = new StrategyEngine.StrategyStateMessage(owner.Id.To<string>(), ProcessStates.Started);
		var dispatch = connector.ProcessOutAsync(message, CancellationToken).AsTask();

		await owner.HookEntered.Task.WaitAsync(CancellationToken);

		try
		{
			dispatch.IsCompleted.AssertFalse("Connector completed before the owning strategy's async state hook.");
			foreign.ProcessState.AreEqual(ProcessStates.Stopped);
		}
		finally
		{
			owner.HookRelease.TrySetResult();
			await dispatch;
		}

		owner.ProcessState.AreEqual(ProcessStates.Started);
		foreign.ProcessState.AreEqual(ProcessStates.Stopped);
	}

	[TestMethod]
	public async Task StrategyEngine_RequestStop_SendsStoppingMessage()
	{
		var host = new FakeHost();
		var pnl = new PnLManager();
		var engine = new StrategyEngine(host, pnl);

		await engine.RequestStartAsync(default);
		await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);
		engine.ProcessState.AreEqual(ProcessStates.Started);

		host.SentMessages.Clear();
		await engine.RequestStopAsync(default);
		await engine.RequestStopAsync(default);

		host.SentMessages.Count.AreEqual(2);
		var msg = host.SentMessages[0] as StrategyEngine.StrategyStateMessage;
		IsNotNull(msg);
		msg.StrategyId.AreEqual(host.StrategyId);
		msg.RequestedState.AreEqual(ProcessStates.Stopping);

		msg = host.SentMessages[1] as StrategyEngine.StrategyStateMessage;
		IsNotNull(msg);
		msg.StrategyId.AreEqual(host.StrategyId);
		msg.RequestedState.AreEqual(ProcessStates.Stopped);
	}

	[TestMethod]
	public async Task StrategyEngine_OnMessage_StateTransition_StoppedToStarted()
	{
		var host = new FakeHost();
		var pnl = new PnLManager();
		var engine = new StrategyEngine(host, pnl);

		ProcessStates? receivedState = null;
		engine.StateChanged += s => receivedState = s;

		await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);

		engine.ProcessState.AreEqual(ProcessStates.Started);
		receivedState.AreEqual(ProcessStates.Started);
	}

	[TestMethod]
	public async Task StrategyEngine_OnMessage_StateTransition_StartedToStopping()
	{
		var host = new FakeHost();
		var pnl = new PnLManager();
		var engine = new StrategyEngine(host, pnl);

		await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);
		engine.ProcessState.AreEqual(ProcessStates.Started);

		ProcessStates? receivedState = null;
		engine.StateChanged += s => receivedState = s;

		await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopping), CancellationToken);

		engine.ProcessState.AreEqual(ProcessStates.Stopping);
		receivedState.AreEqual(ProcessStates.Stopping);
	}

	[TestMethod]
	public async Task StrategyEngine_OnMessage_Level1_UpdatesCurrentPrice()
	{
		var host = new FakeHost();
		var pnl = new PnLManager();
		var engine = new StrategyEngine(host, pnl);

		SecurityId? updatedSecId = null;
		decimal? updatedPrice = null;
		engine.CurrentPriceUpdated += (secId, price, _, _) =>
		{
			updatedSecId = secId;
			updatedPrice = price;
		};

		var secId = Helper.CreateSecurityId();
		var msg = new Level1ChangeMessage
		{
			SecurityId = secId,
			ServerTime = DateTime.UtcNow,
			LocalTime = DateTime.UtcNow,
		};
		msg.Add(Level1Fields.LastTradePrice, 100m);

		await engine.OnMessageAsync(msg, CancellationToken);

		IsTrue(updatedSecId.HasValue);
		updatedSecId.Value.AreEqual(secId);
		updatedPrice.AreEqual(100m);
	}

	[TestMethod]
	public async Task StrategyEngine_CandleOnlyFeedRefreshesPnLOnTheStrategyClock()
	{
		var now = new DateTime(2021, 12, 2, 7, 2, 0, DateTimeKind.Utc);
		var host = new FakeHost { CurrentTime = now, HasPositions = true };
		var engine = new StrategyEngine(host, new PnLManager()) { UnrealizedPnLInterval = TimeSpan.FromMinutes(1) };
		var id = Helper.CreateSecurityId();
		var samples = new List<(DateTime Time, decimal Price)>();
		var price = 0m;
		engine.CurrentPriceUpdated += (_, value, _, _) => price = value;
		engine.PnLRefreshRequired += time => samples.Add((time, price));

		ValueTask Mark(int seconds, decimal close, CandleStates state)
		{
			host.CurrentTime = now.AddSeconds(seconds);
			return engine.OnMessageAsync(new TimeFrameCandleMessage
			{
				SecurityId = id,
				OpenTime = now.AddMinutes(state == CandleStates.Active ? 0 : seconds / 60 - 1),
				ClosePrice = close,
				State = state,
			}, CancellationToken);
		}

		await Mark(0, 324.91m, CandleStates.Finished);
		await Mark(30, 325m, CandleStates.Active);
		await Mark(60, 325.64m, CandleStates.Finished);
		engine.UnrealizedPnLInterval = default;
		await Mark(120, 325.83m, CandleStates.Finished);

		AreEqual(2, samples.Count);
		AreEqual((now, 324.91m), samples[0]);
		AreEqual((now.AddMinutes(1), 325.64m), samples[1]);
	}

	[TestMethod]
	public async Task StrategyEngine_OnMessage_CandleUpdates_CurrentPrice()
	{
		var host = new FakeHost();
		var pnl = new PnLManager();
		var engine = new StrategyEngine(host, pnl);

		SecurityId? updatedSecId = null;
		decimal? updatedPrice = null;
		engine.CurrentPriceUpdated += (secId, price, _, _) =>
		{
			updatedSecId = secId;
			updatedPrice = price;
		};

		var secId = Helper.CreateSecurityId();
		var msg = new TimeFrameCandleMessage
		{
			SecurityId = secId,
			OpenTime = DateTime.UtcNow,
			LocalTime = DateTime.UtcNow,
			ClosePrice = 55.5m,
			OpenPrice = 50m,
			HighPrice = 60m,
			LowPrice = 45m,
		};

		await engine.OnMessageAsync(msg, CancellationToken);

		IsTrue(updatedSecId.HasValue);
		updatedSecId.Value.AreEqual(secId);
		updatedPrice.AreEqual(55.5m);
	}

	[TestMethod]
	public async Task StrategyEngine_RequestStop_WhenAlreadyStopped_NoMessage()
	{
		var host = new FakeHost();
		var pnl = new PnLManager();
		var engine = new StrategyEngine(host, pnl);

		await engine.RequestStopAsync(default);

		host.SentMessages.Count.AreEqual(0);
	}

	[TestMethod]
	public async Task StrategyEngine_ForceStop_ResetsState()
	{
		var host = new FakeHost();
		var pnl = new PnLManager();
		var engine = new StrategyEngine(host, pnl);

		await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);
		engine.ProcessState.AreEqual(ProcessStates.Started);

		engine.ForceStop();
		engine.ProcessState.AreEqual(ProcessStates.Stopped);
	}

	#endregion

	#region OrderPipeline tests

	[TestMethod]
	public void OrderPipeline_TryAttach_NewOrder_ReturnsTrue()
	{
		using var stats = new StatisticManager();
		var pipeline = new OrderPipeline(stats);

		var order = new Order { TransactionId = 1 };

		Order newOrderEvent = null;
		pipeline.NewOrder += o => newOrderEvent = o;

		pipeline.TryAttach(order).AssertTrue();
		pipeline.IsTracked(order).AssertTrue();
		IsNotNull(newOrderEvent);
	}

	[TestMethod]
	public void OrderPipeline_TryAttach_DuplicateOrder_ReturnsFalse()
	{
		using var stats = new StatisticManager();
		var pipeline = new OrderPipeline(stats);

		var order = new Order { TransactionId = 1 };

		pipeline.TryAttach(order).AssertTrue();
		pipeline.TryAttach(order).AssertFalse();
	}

	[TestMethod]
	public void OrderPipeline_TracksOrdersByReference()
	{
		using var stats = new StatisticManager();
		var pipeline = new OrderPipeline(stats);
		var tracked = new Order { TransactionId = 42 };
		var duplicate = new Order { TransactionId = tracked.TransactionId };

		pipeline.TryAttach(tracked).AssertTrue();
		pipeline.IsTracked(tracked).AssertTrue();
		pipeline.IsTracked(duplicate).AssertFalse();
	}

	[TestMethod]
	public void OrderPipeline_ProcessOrder_PendingToActive_FiresRegistered()
	{
		using var stats = new StatisticManager();
		var pipeline = new OrderPipeline(stats);

		var order = new Order
		{
			TransactionId = 1,
			State = OrderStates.Pending,
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			Security = CreateSecurity(),
			Portfolio = CreatePortfolio(),
			Time = DateTime.UtcNow,
		};

		pipeline.TryAttach(order);
		pipeline.ProcessOrder(order, false);

		Order registeredOrder = null;
		pipeline.Registered += o => registeredOrder = o;

		order.State = OrderStates.Active;
		pipeline.ProcessOrder(order, false);

		IsNotNull(registeredOrder);
		AreEqual(order, registeredOrder);
	}

	[TestMethod]
	public void OrderPipeline_ProcessOrder_ActiveChanged_FiresChanged()
	{
		using var stats = new StatisticManager();
		var pipeline = new OrderPipeline(stats);

		var order = new Order
		{
			TransactionId = 1,
			State = OrderStates.Pending,
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			Security = CreateSecurity(),
			Portfolio = CreatePortfolio(),
			Time = DateTime.UtcNow,
		};

		pipeline.TryAttach(order);
		pipeline.ProcessOrder(order, false);

		order.State = OrderStates.Active;
		pipeline.ProcessOrder(order, false);

		Order changedOrder = null;
		pipeline.Changed += o => changedOrder = o;

		pipeline.ProcessOrder(order, true);

		IsNotNull(changedOrder);
		AreEqual(order, changedOrder);
	}

	[TestMethod]
	public void OrderPipeline_Commission_AccumulatesFromOrders()
	{
		using var stats = new StatisticManager();
		var pipeline = new OrderPipeline(stats);

		var order1 = new Order
		{
			TransactionId = 1,
			State = OrderStates.Pending,
			Commission = 5m,
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			Security = CreateSecurity(),
			Portfolio = CreatePortfolio(),
			Time = DateTime.UtcNow,
		};

		pipeline.TryAttach(order1);
		pipeline.ProcessOrder(order1, false);

		order1.State = OrderStates.Active;
		pipeline.ProcessOrder(order1, false);

		pipeline.Commission.AreEqual(5m);
	}

	[TestMethod]
	public void OrderPipeline_Reset_ClearsAll()
	{
		using var stats = new StatisticManager();
		var pipeline = new OrderPipeline(stats);

		var order = new Order { TransactionId = 1 };
		pipeline.TryAttach(order);

		pipeline.Reset();

		pipeline.IsTracked(order).AssertFalse();
		pipeline.Orders.Any().AssertFalse();
	}

	#endregion

	#region TradePipeline tests

	[TestMethod]
	public void TradePipeline_TryAdd_NewTrade_ReturnsTrue_FiresEvent()
	{
		var pnl = new PnLManager();
		using var stats = new StatisticManager();
		var pipeline = new TradePipeline(pnl, stats, _ => { });

		var trade = CreateMyTrade(1, 100m, 10m);

		MyTrade addedTrade = null;
		pipeline.TradeAdded += t => addedTrade = t;

		pipeline.TryAdd(trade).AssertTrue();

		IsNotNull(addedTrade);
		AreEqual(trade, addedTrade);
	}

	[TestMethod]
	public void TradePipeline_TryAdd_DuplicateTrade_ReturnsFalse()
	{
		var pnl = new PnLManager();
		using var stats = new StatisticManager();
		var pipeline = new TradePipeline(pnl, stats, _ => { });

		var trade = CreateMyTrade(1, 100m, 10m);

		pipeline.TryAdd(trade).AssertTrue();
		pipeline.TryAdd(trade).AssertFalse();
	}

	[TestMethod]
	public void TradePipeline_Commission_AccumulatesAcrossTrades()
	{
		var pnl = new PnLManager();
		using var stats = new StatisticManager();
		var pipeline = new TradePipeline(pnl, stats, _ => { });

		var trade1 = CreateMyTrade(1, 100m, 10m, commission: 2m);
		var trade2 = CreateMyTrade(2, 101m, 5m, commission: 3m);

		pipeline.TryAdd(trade1);
		pipeline.TryAdd(trade2);

		pipeline.Commission.AreEqual(5m);
	}

	[TestMethod]
	public void TradePipeline_Slippage_AccumulatesAcrossTrades()
	{
		var pnl = new PnLManager();
		using var stats = new StatisticManager();
		var pipeline = new TradePipeline(pnl, stats, _ => { });

		var trade1 = CreateMyTrade(1, 100m, 10m, slippage: 0.5m);
		var trade2 = CreateMyTrade(2, 101m, 5m, slippage: 0.3m);

		pipeline.TryAdd(trade1);
		pipeline.TryAdd(trade2);

		pipeline.Slippage.AreEqual(0.8m);
	}

	[TestMethod]
	public void TradePipeline_Reset_ClearsAll()
	{
		var pnl = new PnLManager();
		using var stats = new StatisticManager();
		var pipeline = new TradePipeline(pnl, stats, _ => { });

		var trade = CreateMyTrade(1, 100m, 10m, commission: 2m);
		pipeline.TryAdd(trade);

		pipeline.Reset();

		IsNull(pipeline.Commission);
		IsNull(pipeline.Slippage);
		pipeline.MyTrades.Any().AssertFalse();
	}

	// Wraps a real PnL manager so one stage of the trade pipeline can be made to fail for a single
	// delivery and the very same trade then redelivered.
	private sealed class FailingPnLManager(IPnLManager inner) : IPnLManager
	{
		private readonly IPnLManager _inner = inner ?? throw new ArgumentNullException(nameof(inner));

		public bool FailUpdateSecurity { get; set; }
		public bool FailProcessTrade { get; set; }

		// Fills the manager actually took in - a redelivery it recognises as already valued does not count.
		public int FillsTaken { get; private set; }

		public decimal RealizedPnL => _inner.RealizedPnL;

		public decimal UnrealizedPnL => _inner.UnrealizedPnL;

		public void Reset() => _inner.Reset();

		public void UpdateSecurity(Level1ChangeMessage l1Msg)
		{
			if (FailUpdateSecurity)
				throw new InvalidOperationException("security feed failed");

			_inner.UpdateSecurity(l1Msg);
		}

		public PnLInfo ProcessMessage(Message message, ICollection<PortfolioPnLManager> changedPortfolios = null)
		{
			var isFill = message is ExecutionMessage { TradeId: not null };

			if (isFill && FailProcessTrade)
				throw new InvalidOperationException("pnl failed");

			var info = _inner.ProcessMessage(message, changedPortfolios);

			if (isFill && info is not null)
				FillsTaken++;

			return info;
		}

		public async Task LoadAsync(SettingsStorage storage, CancellationToken cancellationToken)
		{
			await _inner.LoadAsync(storage, cancellationToken);
		}

		public async Task SaveAsync(SettingsStorage storage, CancellationToken cancellationToken)
		{
			await _inner.SaveAsync(storage, cancellationToken);
		}

		public ValueTask<IPnLManager> CloneAsync(CancellationToken cancellationToken) => _inner.CloneAsync(cancellationToken);
	}

	// The same idea for the statistics stage, which runs last.
	private sealed class FailingStatisticManager(IStatisticManager inner) : IStatisticManager
	{
		private readonly IStatisticManager _inner = inner ?? throw new ArgumentNullException(nameof(inner));

		public bool FailAddMyTrade { get; set; }

		public int MyTradesAdded { get; private set; }

		public IStatisticParameter[] Parameters => _inner.Parameters;

		public void AddPnL(DateTime time, decimal pnl, decimal? commission) => _inner.AddPnL(time, pnl, commission);

		public void AddPosition(DateTime time, decimal position) => _inner.AddPosition(time, position);

		public void AddMyTrade(PnLInfo info)
		{
			if (FailAddMyTrade)
				throw new InvalidOperationException("statistics failed");

			_inner.AddMyTrade(info);
			MyTradesAdded++;
		}

		public void AddNewOrder(Order order) => _inner.AddNewOrder(order);

		public void AddChangedOrder(Order order) => _inner.AddChangedOrder(order);

		public void AddRegisterFailedOrder(OrderFail fail) => _inner.AddRegisterFailedOrder(fail);

		public void AddFailedOrderCancel(OrderFail fail) => _inner.AddFailedOrderCancel(fail);

		public void Reset() => _inner.Reset();

		public async Task LoadAsync(SettingsStorage storage, CancellationToken cancellationToken)
		{
			await _inner.LoadAsync(storage, cancellationToken);
		}

		public async Task SaveAsync(SettingsStorage storage, CancellationToken cancellationToken)
		{
			await _inner.SaveAsync(storage, cancellationToken);
		}

		public void Dispose() => _inner.Dispose();
	}

	// The statistic manager setter is protected, and the statistics stage has to be made to fail.
	private sealed class StatsSwapStrategy : Strategy
	{
		public void UseStatisticManager(IStatisticManager manager) => StatisticManager = manager;
	}

	private static Subscription StartTransactionSubscription(Strategy strategy)
	{
		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);
		return sub;
	}

	// Registers one order the way the connector delivers it - Pending, then Active - and builds its fill
	// without delivering it, so a caller can deliver, fail, and redeliver the same trade object.
	private static MyTrade PrepareFill(Strategy strategy, Subscription sub, Security security, Portfolio portfolio,
		Sides side, decimal price, decimal volume, long txId, long tradeId, decimal commission)
	{
		var order = CreateNewFeatureOrder(strategy, security, portfolio, side, price, volume, txId);
		order.Balance = order.Volume;

		strategy.OnConnectorOrderReceived(sub, order);

		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		var trade = CreateNewFeatureTrade(order, tradeId, price, volume);
		trade.Commission = commission;

		return trade;
	}

	// The opening leg the retry tests share: a clean buy of 10 at 100 carrying 2 of commission.
	private static void DeliverOpeningLeg(Strategy strategy, Subscription sub, Security security, Portfolio portfolio)
		=> strategy.OnTradeReceived(sub, PrepareFill(strategy, sub, security, portfolio,
			Sides.Buy, 100m, 10m, txId: 1, tradeId: 1, commission: 2m));

	// What every retry test is entitled to once the closing fill has been redelivered: long 10 at 100
	// closed by 4 at 110 leaves position 10 - 4 = 6, realized PnL (110 - 100) * 4 = 40 (step price is
	// unset, so the multiplier is 1) and commission 2 + 3 = 5. Each fill counts once, not zero times
	// because the retry was refused and not twice because it was replayed.
	private static void AssertBothFillsAppliedOnce(Strategy strategy, FailingPnLManager pnl, List<MyTrade> ownTrades)
	{
		AreEqual(6m, strategy.Position, "10 bought, 4 sold");
		AreEqual(40m, pnl.RealizedPnL, "(110 - 100) * 4");
		AreEqual<decimal?>(5m, strategy.Commission, "2 on the opening fill plus 3 on the closing one");
		AreEqual(2, pnl.FillsTaken, "Each fill is valued exactly once");
		AreEqual(2, strategy.MyTrades.Count(), "Each fill is tracked exactly once");
		AreEqual(2, ownTrades.Count, "Each fill is reported to the strategy exactly once");
	}

	[TestMethod]
	public void TradePipeline_SecurityFeedFailsThenTradeRedelivered_AppliesFillExactlyOnce()
	{
		// Position handling and commission accumulation precede the security snapshot, while publication
		// waits for the whole pipeline. A redelivery must finish the remaining stages exactly once.

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var pnl = new FailingPnLManager(new PnLManager());

		var strategy = new Strategy
		{
			Connector = CreateMockConnector().Object,
			Security = security,
			Portfolio = portfolio,
			PnLManager = pnl,
		};

		var ownTrades = new List<MyTrade>();
		strategy.OwnTradeReceived += (_, t) => ownTrades.Add(t);

		var sub = StartTransactionSubscription(strategy);

		DeliverOpeningLeg(strategy, sub, security, portfolio);

		var closing = PrepareFill(strategy, sub, security, portfolio,
			Sides.Sell, 110m, 4m, txId: 2, tradeId: 2, commission: 3m);

		pnl.FailUpdateSecurity = true;
		Throws<InvalidOperationException>(() => strategy.OnTradeReceived(sub, closing));

		pnl.FailUpdateSecurity = false;
		strategy.OnTradeReceived(sub, closing);

		AssertBothFillsAppliedOnce(strategy, pnl, ownTrades);
	}

	[TestMethod]
	public void TradePipeline_PnLStageFailsThenTradeRedelivered_AppliesFillExactlyOnce()
	{
		// The PnL stage runs after position handling and commission accumulation. Redelivering the fill
		// must complete the remaining stages without applying the earlier ones twice.

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var pnl = new FailingPnLManager(new PnLManager());

		var strategy = new Strategy
		{
			Connector = CreateMockConnector().Object,
			Security = security,
			Portfolio = portfolio,
			PnLManager = pnl,
		};

		var ownTrades = new List<MyTrade>();
		strategy.OwnTradeReceived += (_, t) => ownTrades.Add(t);

		var sub = StartTransactionSubscription(strategy);

		DeliverOpeningLeg(strategy, sub, security, portfolio);

		var closing = PrepareFill(strategy, sub, security, portfolio,
			Sides.Sell, 110m, 4m, txId: 2, tradeId: 2, commission: 3m);

		pnl.FailProcessTrade = true;
		Throws<InvalidOperationException>(() => strategy.OnTradeReceived(sub, closing));

		pnl.FailProcessTrade = false;
		strategy.OnTradeReceived(sub, closing);

		AssertBothFillsAppliedOnce(strategy, pnl, ownTrades);
	}

	[TestMethod]
	public void TradePipeline_StatisticsStageFailsThenTradeRedelivered_AppliesFillExactlyOnce()
	{
		// The statistics stage runs last, after position, commission and PnL have all moved. Redelivering
		// the fill must finish it off rather than be turned away as a duplicate.

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var pnl = new FailingPnLManager(new PnLManager());

		using var innerStats = new StatisticManager();
		var stats = new FailingStatisticManager(innerStats);

		var strategy = new StatsSwapStrategy
		{
			Connector = CreateMockConnector().Object,
			Security = security,
			Portfolio = portfolio,
			PnLManager = pnl,
		};

		strategy.UseStatisticManager(stats);

		var ownTrades = new List<MyTrade>();
		strategy.OwnTradeReceived += (_, t) => ownTrades.Add(t);

		var sub = StartTransactionSubscription(strategy);

		DeliverOpeningLeg(strategy, sub, security, portfolio);

		var closing = PrepareFill(strategy, sub, security, portfolio,
			Sides.Sell, 110m, 4m, txId: 2, tradeId: 2, commission: 3m);

		stats.FailAddMyTrade = true;
		Throws<InvalidOperationException>(() => strategy.OnTradeReceived(sub, closing));

		stats.FailAddMyTrade = false;
		strategy.OnTradeReceived(sub, closing);

		AssertBothFillsAppliedOnce(strategy, pnl, ownTrades);
		AreEqual(2, stats.MyTradesAdded, "Each fill reaches the statistics exactly once");
	}

	#endregion

	#region PositionPipeline tests

	[TestMethod]
	public void PositionPipeline_Process_NewPosition_FiresNewEvent()
	{
		using var stats = new StatisticManager();
		var pipeline = new PositionPipeline(stats);

		Position received = null;
		pipeline.NewPosition += p => received = p;

		var position = new Position
		{
			Security = CreateSecurity(),
			Portfolio = CreatePortfolio(),
			CurrentValue = 100,
			LocalTime = DateTime.UtcNow,
		};

		pipeline.Process(position, isNew: true);

		IsNotNull(received);
		AreEqual(position, received);
	}

	[TestMethod]
	public void PositionPipeline_Process_ExistingPosition_FiresChangedEvent()
	{
		using var stats = new StatisticManager();
		var pipeline = new PositionPipeline(stats);

		Position newReceived = null;
		Position changedReceived = null;
		pipeline.NewPosition += p => newReceived = p;
		pipeline.PositionChanged += p => changedReceived = p;

		var position = new Position
		{
			Security = CreateSecurity(),
			Portfolio = CreatePortfolio(),
			CurrentValue = 100,
			LocalTime = DateTime.UtcNow,
		};

		pipeline.Process(position, isNew: false);

		IsNull(newReceived);
		IsNotNull(changedReceived);
		AreEqual(position, changedReceived);
	}

	#endregion

	#region SubscriptionRegistry tests

	[TestMethod]
	public void SubscriptionRegistry_StoppingTheStrategyAndItsElementsCancelsEachRequestOnce()
	{
		var registry = new SubscriptionRegistry(new FakeHost());
		var removed = new Subscription(DataType.Level1);
		var remaining = new Subscription(DataType.Level1);
		var cancellations = new List<Subscription>();
		registry.UnsubscriptionRequested += cancellations.Add;
		registry.Subscribe(removed);
		registry.Subscribe(remaining);

		registry.UnSubscribe(removed);
		registry.UnSubscribeAll(globalAndLocal: false);
		registry.UnSubscribe(remaining);

		cancellations.Count(s => s == removed).AssertEqual(1);
		cancellations.Count(s => s == remaining).AssertEqual(1);
		registry.Subscriptions.Any().AssertFalse();
	}

	[TestMethod]
	public void SubscriptionRegistry_OnlyRetryCancellationAfterFailure()
	{
		var registry = new SubscriptionRegistry(new FakeHost());
		var sub = new Subscription(DataType.Level1);
		registry.Subscribe(sub);
		var attempts = 0;
		registry.UnsubscriptionRequested += s =>
		{
			if (++attempts == 1)
				throw new InvalidOperationException();
		};

		ThrowsExactly<InvalidOperationException>(() => registry.UnSubscribe(sub));
		registry.UnSubscribe(sub);
		registry.UnSubscribe(sub);
		registry.CanProcess(sub).AssertTrue();
		registry.UnSubscribeAll(globalAndLocal: true);
		attempts.AssertEqual(2);
	}

	[TestMethod]
	public void SubscriptionRegistry_Subscribe_AddsToTracking()
	{
		var host = new FakeHost();
		var registry = new SubscriptionRegistry(host);

		var sub = new Subscription(DataType.Level1);

		Subscription requested = null;
		registry.SubscriptionRequested += s => requested = s;

		registry.Subscribe(sub);

		registry.CanProcess(sub).AssertTrue();
		IsNotNull(requested);
		AreEqual(sub, requested);
		AreNotEqual(0L, sub.TransactionId);
	}

	[TestMethod]
	public void SubscriptionRegistry_Subscribe_WhenSuspended_QueuesSubscription()
	{
		var host = new FakeHost();
		var registry = new SubscriptionRegistry(host);

		Subscription requested = null;
		registry.SubscriptionRequested += s => requested = s;

		registry.SuspendRules();
		registry.IsRulesSuspended.AssertTrue();

		var sub = new Subscription(DataType.Level1);
		registry.Subscribe(sub);

		registry.CanProcess(sub).AssertTrue();
		IsNull(requested);
	}

	[TestMethod]
	public void SubscriptionRegistry_ResumeRules_SendsQueuedSubscriptions()
	{
		var host = new FakeHost();
		var registry = new SubscriptionRegistry(host);

		var requestedSubs = new List<Subscription>();
		registry.SubscriptionRequested += s => requestedSubs.Add(s);

		registry.SuspendRules();

		var sub1 = new Subscription(DataType.Level1);
		var sub2 = new Subscription(DataType.Ticks);
		registry.Subscribe(sub1);
		registry.Subscribe(sub2);

		requestedSubs.Count.AreEqual(0);

		registry.ResumeRules();

		requestedSubs.Count.AreEqual(2);
		requestedSubs.Contains(sub1).AssertTrue();
		requestedSubs.Contains(sub2).AssertTrue();
		registry.IsRulesSuspended.AssertFalse();
	}

	[TestMethod]
	public void SubscriptionRegistry_CanProcess_UntrackedSubscription_ReturnsFalse()
	{
		var host = new FakeHost();
		var registry = new SubscriptionRegistry(host);

		var sub = new Subscription(DataType.Level1);

		registry.CanProcess(sub).AssertFalse();
	}

	[TestMethod]
	public void SubscriptionRegistry_UnSubscribe_WhenSuspended_RemovesFromQueue()
	{
		var host = new FakeHost();
		var registry = new SubscriptionRegistry(host);

		registry.SuspendRules();

		var sub = new Subscription(DataType.Level1);
		registry.Subscribe(sub);

		registry.CanProcess(sub).AssertTrue();

		registry.UnSubscribe(sub);

		registry.CanProcess(sub).AssertFalse();
	}

	[TestMethod]
	public void SubscriptionRegistry_TryGetById_ReturnsSubscription()
	{
		var host = new FakeHost();
		var registry = new SubscriptionRegistry(host);

		var sub = new Subscription(DataType.Level1);
		registry.Subscribe(sub);

		var found = registry.TryGetById(sub.TransactionId);
		IsNotNull(found);
		AreEqual(sub, found);
	}

	[TestMethod]
	public void SubscriptionRegistry_DuplicateTransactionIdDoesNotLeaveHalfRegisteredSubscription()
	{
		var registry = new SubscriptionRegistry(new FakeHost());
		var first = new Subscription(DataType.Level1) { TransactionId = 42 };
		var duplicate = new Subscription(DataType.Ticks) { TransactionId = 42 };

		registry.Subscribe(first);
		Throws<ArgumentException>(() => registry.Subscribe(duplicate));

		registry.CanProcess(first).AssertTrue();
		registry.CanProcess(duplicate).AssertFalse();
		registry.TryGetById(42).AssertSame(first);
		registry.Subscriptions.Count().AssertEqual(1);
	}

	[TestMethod]
	public void SubscriptionRegistry_Reset_ClearsAll()
	{
		var host = new FakeHost();
		var registry = new SubscriptionRegistry(host);

		var sub = new Subscription(DataType.Level1);
		registry.Subscribe(sub);

		registry.SuspendRules();
		registry.IsRulesSuspended.AssertTrue();

		registry.Reset();

		registry.CanProcess(sub).AssertFalse();
		registry.IsRulesSuspended.AssertFalse();
		IsNull(registry.TryGetById(sub.TransactionId));
	}

	[TestMethod]
	public void SubscriptionRegistry_MultipleSuspend_RequiresMultipleResume()
	{
		var host = new FakeHost();
		var registry = new SubscriptionRegistry(host);

		var requestedSubs = new List<Subscription>();
		registry.SubscriptionRequested += s => requestedSubs.Add(s);

		registry.SuspendRules();
		registry.SuspendRules();

		var sub = new Subscription(DataType.Level1);
		registry.Subscribe(sub);

		registry.ResumeRules();
		registry.IsRulesSuspended.AssertTrue();
		requestedSubs.Count.AreEqual(0);

		registry.ResumeRules();
		registry.IsRulesSuspended.AssertFalse();
		requestedSubs.Count.AreEqual(1);
	}

	[TestMethod]
	public void SubscriptionRegistry_UnSubscribeAllWhileSuspended_DoesNotSendCancelledSubscriptionOnResume()
	{
		// A subscription cancelled while the rules are suspended is no longer wanted, so resuming must
		// not hand it to the connector after the fact.

		var host = new FakeHost();
		var registry = new SubscriptionRegistry(host);

		var requested = new List<Subscription>();
		registry.SubscriptionRequested += requested.Add;

		registry.SuspendRules();

		var sub = new Subscription(DataType.Level1);
		registry.Subscribe(sub);

		registry.UnSubscribeAll(globalAndLocal: true);

		registry.CanProcess(sub).AssertFalse();

		registry.ResumeRules();

		AreEqual(0, requested.Count, "A cancelled subscription must not be sent when the rules resume");
		IsNull(registry.TryGetById(sub.TransactionId), "A cancelled subscription is no longer addressable by id");
	}

	[TestMethod]
	public void SubscriptionRegistry_UnSubscribeAllLocalWhileSuspended_ResumesOnlyGlobalSubscription()
	{
		// UnSubscribeAll(false) spares the global lookups and cancels the local ones; the resume owes the
		// connector the survivor only.

		var host = new FakeHost();
		var registry = new SubscriptionRegistry(host);

		var requested = new List<Subscription>();
		registry.SubscriptionRequested += requested.Add;

		registry.SuspendRules();

		var local = new Subscription(DataType.Level1);
		var globalLookup = new Subscription(DataType.Securities);

		registry.Subscribe(local);
		registry.Subscribe(globalLookup, isGlobal: true);

		registry.UnSubscribeAll(globalAndLocal: false);

		registry.CanProcess(local).AssertFalse();
		registry.CanProcess(globalLookup).AssertTrue();

		registry.ResumeRules();

		AreEqual(1, requested.Count, "Only the global lookup outlives an unsubscribe of the local subscriptions");
		AreSame(globalLookup, requested.FirstOrDefault());
	}

	[TestMethod]
	public void SubscriptionRegistry_NestedSuspendUnSubscribeAll_DoesNotSendCancelledSubscriptionOnFinalResume()
	{
		// The queue is flushed by the resume that unwinds the last suspend, so the cancellation has to
		// outlive the whole nesting, not just the innermost level.

		var host = new FakeHost();
		var registry = new SubscriptionRegistry(host);

		var requested = new List<Subscription>();
		registry.SubscriptionRequested += requested.Add;

		registry.SuspendRules();
		registry.SuspendRules();

		var sub = new Subscription(DataType.Level1);
		registry.Subscribe(sub);

		registry.UnSubscribeAll(globalAndLocal: true);

		registry.ResumeRules();

		registry.IsRulesSuspended.AssertTrue();
		AreEqual(0, requested.Count, "The inner resume flushes nothing");

		registry.ResumeRules();

		registry.IsRulesSuspended.AssertFalse();
		AreEqual(0, requested.Count, "A cancelled subscription must not be sent when the last suspend unwinds");
	}

	[TestMethod]
	public void SubscriptionRegistry_UnSubscribeAllWhileSuspended_UnsubscribesOnlyWhatWasSent()
	{
		// UnSubscribe drops a still-queued subscription without telling the connector, because the
		// connector never heard of it. UnSubscribeAll cancels both kinds and owes the same answer.

		var host = new FakeHost();
		var registry = new SubscriptionRegistry(host);

		var unsubscribed = new List<Subscription>();
		registry.UnsubscriptionRequested += unsubscribed.Add;

		var sent = new Subscription(DataType.Level1);
		registry.Subscribe(sent);

		registry.SuspendRules();

		var queued = new Subscription(DataType.Ticks);
		registry.Subscribe(queued);

		registry.UnSubscribeAll(globalAndLocal: true);

		AreEqual(1, unsubscribed.Count, "Only the subscription the connector actually received is unsubscribed");
		AreSame(sent, unsubscribed.FirstOrDefault());

		registry.CanProcess(sent).AssertFalse();
		registry.CanProcess(queued).AssertFalse();
	}

	#endregion

	#region Helpers

	private static Security CreateSecurity(string code = null)
	{
		return new Security
		{
			Id = code ?? Helper.CreateSecurityId().ToStringId(),
			Board = ExchangeBoard.Nyse,
			PriceStep = 0.01m,
		};
	}

	private static Portfolio CreatePortfolio(string name = "test_portfolio")
	{
		return new Portfolio { Name = name };
	}

	private static MyTrade CreateMyTrade(long tradeId, decimal price, decimal volume, decimal? commission = null, decimal? slippage = null)
	{
		var security = CreateSecurity();
		return new MyTrade
		{
			Order = new Order
			{
				TransactionId = tradeId * 100,
				Security = security,
				Portfolio = CreatePortfolio(),
				Side = Sides.Buy,
				Price = price,
				Volume = volume,
				Time = DateTime.UtcNow,
			},
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = tradeId,
				TradePrice = price,
				TradeVolume = volume,
				SecurityId = security.ToSecurityId(),
				ServerTime = DateTime.UtcNow,
			},
			Commission = commission,
			Slippage = slippage,
		};
	}

	#endregion

	#region Strategy composite tests

	// Test strategy that inherits Strategy and records all hook calls.
	private class BuyOnSignalStrategy : Strategy
	{
		public List<ProcessStates> StateChanges { get; } = [];
		public List<(SecurityId SecId, decimal Price)> PriceUpdates { get; } = [];
		public List<Order> RegisteredOrders { get; } = [];
		public List<Order> ChangedOrders { get; } = [];
		public List<Order> ReceivedOrders { get; } = [];
		public List<MyTrade> ReceivedTrades { get; } = [];
		public List<Position> NewPositions { get; } = [];
		public List<Position> ChangedPositions { get; } = [];

		public decimal? BuySignalPrice { get; set; }
		public Security TradeSecurity { get; set; }
		public Portfolio TradePortfolio { get; set; }

		protected override ValueTask OnStateChangedAsync(ProcessStates state, CancellationToken cancellationToken)
		{
			StateChanges.Add(state);
			return default;
		}

		protected override void OnCurrentPriceUpdated(SecurityId secId, decimal price, DateTime serverTime, DateTime localTime)
		{
			PriceUpdates.Add((secId, price));

			if (BuySignalPrice != null && price >= BuySignalPrice.Value && ProcessState == ProcessStates.Started)
			{
				var order = new Order
				{
					TransactionId = 42,
					Side = Sides.Buy,
					Price = price,
					Volume = 5,
					Security = TradeSecurity,
					Portfolio = TradePortfolio,
					Time = serverTime,
				};
				RegisterOrder(order);
			}
		}

		protected override void OnOrderRegistered(Order order)
		{
			RegisteredOrders.Add(order);
		}

		protected override void OnOrderChanged(Order order)
		{
			ChangedOrders.Add(order);
		}

		protected override void OnOrderReceived(Order order)
			=> ReceivedOrders.Add(order);

		protected override void OnOwnTradeReceived(MyTrade trade)
		{
			ReceivedTrades.Add(trade);
		}

		protected override void OnNewPosition(Position position)
		{
			NewPositions.Add(position);
		}

		protected override void OnPositionChanged(Position position)
		{
			ChangedPositions.Add(position);
		}
	}

	private static Mock<IConnector> CreateMockConnector()
	{
		var mock = new Mock<IConnector>();
		mock.Setup(c => c.TransactionIdGenerator).Returns(new IncrementalIdGenerator());
		return mock;
	}

	private static ValueTask MarkStartedAsync(Strategy strategy, CancellationToken cancellationToken)
		=> strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), cancellationToken);

	[TestMethod]
	public async Task Composite_StateTransitions_AllHooksCalled()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };

		// initial state
		strategy.ProcessState.AreEqual(ProcessStates.Stopped);
		strategy.StateChanges.Count.AreEqual(0);

		// start
		await strategy.StartAsync();
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);

		strategy.ProcessState.AreEqual(ProcessStates.Started);
		strategy.StateChanges.Count.AreEqual(1);
		strategy.StateChanges[0].AreEqual(ProcessStates.Started);

		// stop
		await strategy.StopAsync();
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopping), CancellationToken);

		strategy.ProcessState.AreEqual(ProcessStates.Stopping);
		strategy.StateChanges.Count.AreEqual(2);
		strategy.StateChanges[1].AreEqual(ProcessStates.Stopping);
	}

	[TestMethod]
	public async Task Composite_RegisterOrder_DelegatesToConnector()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };
		await MarkStartedAsync(strategy, CancellationToken);

		var order = new Order
		{
			TransactionId = 1,
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			Security = CreateSecurity(),
			Portfolio = CreatePortfolio(),
		};

		strategy.RegisterOrder(order);
		connMock.Verify(c => c.RegisterOrder(order), Times.Once);
	}

	[TestMethod]
	public async Task Composite_CancelOrder_DelegatesToConnector()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };
		await MarkStartedAsync(strategy, CancellationToken);

		// The order must be a started, owned order for the public CancelOrder guards to let it through.
		var order = RegisterOwnActiveOrder(strategy, connMock);
		connMock.Invocations.Clear();

		strategy.CancelOrder(order);
		connMock.Verify(c => c.CancelOrder(order), Times.Once);
	}

	[TestMethod]
	public void Composite_PriceUpdate_HookCalledWithExactValues()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };

		var secId = Helper.CreateSecurityId();
		var serverTime = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);
		var localTime = new DateTime(2025, 6, 1, 12, 0, 1, DateTimeKind.Utc);

		var msg = new Level1ChangeMessage
		{
			SecurityId = secId,
			ServerTime = serverTime,
			LocalTime = localTime,
		};
		msg.Add(Level1Fields.LastTradePrice, 42.5m);

		strategy.OnNewMessage(msg, CancellationToken).GetAwaiter().GetResult();

		strategy.PriceUpdates.Count.AreEqual(1);
		strategy.PriceUpdates[0].SecId.AreEqual(secId);
		strategy.PriceUpdates[0].Price.AreEqual(42.5m);
	}

	[TestMethod]
	public void Composite_SubscriptionFiltering_UntrackedIgnored()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };

		var trackedSub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(trackedSub);

		var untrackedSub = new Subscription(DataType.Ticks);

		var security = CreateSecurity();
		var order = new Order
		{
			TransactionId = 1,
			State = OrderStates.Active,
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			Security = security,
			Portfolio = CreatePortfolio(),
			UserOrderId = strategy.Id.To<string>(),
			Time = DateTime.UtcNow,
		};

		// untracked subscription — order NOT attached
		strategy.OnConnectorOrderReceived(untrackedSub, order);
		strategy.OrderProcessor.IsTracked(order).AssertFalse();
		strategy.OrderProcessor.Orders.Any().AssertFalse();

		// tracked subscription — order attached
		strategy.OnConnectorOrderReceived(trackedSub, order);
		strategy.OrderProcessor.IsTracked(order).AssertTrue();
		strategy.OrderProcessor.Orders.Count().AreEqual(1);
		strategy.OrderProcessor.Orders.First().AreEqual(order);
	}

	[TestMethod]
	public void Composite_TradeIgnoredForUntrackedOrder()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var trade = CreateMyTrade(1, 100m, 10m, commission: 2m);
		// do NOT attach the order

		strategy.OnTradeReceived(sub, trade);

		strategy.Trades.MyTrades.Any().AssertFalse();
		strategy.ReceivedTrades.Count.AreEqual(0);
		IsNull(strategy.Trades.Commission);
	}

	/// <summary>
	/// A fill is booked from the subscription the strategy owns, like every other notification it
	/// receives. The connector addresses a fill to each subscription that owns the order, so a
	/// started strategy - which subscribes its own order lookup - is always among them; acting on a
	/// foreign delivery instead would book the same fill from whichever one happened to arrive first.
	/// </summary>
	[TestMethod]
	public void Composite_TradeIsTakenFromTheStrategysOwnSubscription()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };

		var strategySub = strategy.OrderLookup;
		strategy.Subscriptions.Subscribe(strategySub);
		Subscription receivedSubscription = null;
		MyTrade receivedByRule = null;
		strategy.OwnTradeReceived += (subscription, _) => receivedSubscription = subscription;
		strategy.WhenOwnTradeReceived().Do(trade => receivedByRule = trade).Apply(strategy);

		var security = CreateSecurity();
		var order = new Order
		{
			TransactionId = 1,
			State = OrderStates.Active,
			Side = Sides.Buy,
			Price = 100m,
			Volume = 10m,
			Balance = 10m,
			Security = security,
			Portfolio = CreatePortfolio(),
			UserOrderId = strategy.Id.To<string>(),
			StrategyId = strategy.Id.To<string>(),
			Time = DateTime.UtcNow,
		};

		strategy.OnConnectorOrderReceived(strategySub, order);

		var trade = CreateNewFeatureTrade(order, 1, 100m, 10m);

		strategy.OnTradeReceived(new Subscription(DataType.Transactions), trade);

		strategy.ReceivedTrades.Count.AreEqual(0);
		strategy.Trades.MyTrades.Any().AssertFalse();
		IsNull(receivedSubscription);
		IsNull(receivedByRule);

		strategy.OnTradeReceived(strategySub, trade);

		strategy.ReceivedTrades.Count.AreEqual(1);
		strategy.Trades.MyTrades.Count().AreEqual(1);
		receivedSubscription.AssertSame(strategySub);
		receivedByRule.AssertSame(trade);
	}

	[TestMethod]
	public void Composite_ConnectorOwnedTrade_IsolatedAndDeduplicated()
	{
		var connector = CreateMockConnector().Object;
		using var owner = new BuyOnSignalStrategy { Connector = connector };
		using var foreign = new BuyOnSignalStrategy { Connector = connector };
		var ownerSubscription = owner.OrderLookup;
		var foreignSubscription = foreign.OrderLookup;
		owner.Subscriptions.Subscribe(ownerSubscription);
		foreign.Subscriptions.Subscribe(foreignSubscription);

		var order = new Order
		{
			TransactionId = 1,
			State = OrderStates.Active,
			Side = Sides.Buy,
			Price = 100m,
			Volume = 10m,
			Balance = 10m,
			Security = CreateSecurity(),
			Portfolio = CreatePortfolio(),
			UserOrderId = owner.Id.To<string>(),
			StrategyId = owner.Id.To<string>(),
			Time = DateTime.UtcNow,
		};

		owner.OnConnectorOrderReceived(ownerSubscription, order);

		var connectorSubscription = new Subscription(DataType.Transactions);
		var trade = CreateNewFeatureTrade(order, 1, 100m, 4m);
		var receivedCount = 0;
		owner.OwnTradeReceived += (_, _) => receivedCount++;

		foreign.OnTradeReceived(foreignSubscription, trade);
		owner.OnTradeReceived(connectorSubscription, trade);
		owner.OnTradeReceived(ownerSubscription, trade);

		foreign.Trades.MyTrades.Any().AssertFalse();
		owner.Trades.MyTrades.Count().AssertEqual(1);
		order.Balance.AssertEqual(6m);
		receivedCount.AssertEqual(1);
	}

	[TestMethod]
	public void Composite_TradeReservation_IsNotPublishedDuringOrderCallbacks()
	{
		var connector = CreateMockConnector().Object;
		using var strategy = new BuyOnSignalStrategy { Connector = connector };
		var subscription = strategy.OrderLookup;
		strategy.Subscriptions.Subscribe(subscription);
		var order = new Order
		{
			TransactionId = 1,
			State = OrderStates.Active,
			Side = Sides.Buy,
			Price = 100m,
			Volume = 10m,
			Balance = 10m,
			Security = CreateSecurity(),
			Portfolio = CreatePortfolio(),
			UserOrderId = strategy.Id.To<string>(),
			StrategyId = strategy.Id.To<string>(),
			Time = DateTime.UtcNow,
		};
		strategy.OnConnectorOrderReceived(subscription, order);

		var trade = CreateNewFeatureTrade(order, 1, 100m, 4m);
		bool? publishedDuringOrderCallback = null;

#pragma warning disable CS0618 // The compatibility event exposes the order callback boundary under test.
		strategy.OrderChanged += _ =>
		{
			publishedDuringOrderCallback = strategy.Trades.Contains(trade) || strategy.Trades.MyTrades.Any();
			strategy.OnTradeReceived(subscription, trade);
		};
#pragma warning restore CS0618

		strategy.OnTradeReceived(subscription, trade);

		publishedDuringOrderCallback.AssertEqual(false);
		strategy.Trades.MyTrades.Single().AssertSame(trade);
		order.Balance.AssertEqual(6m);
	}

	[TestMethod]
	public async Task Composite_FullOrderLifecycle_AllValuesVerified()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var order = new Order
		{
			TransactionId = 1,
			State = OrderStates.Pending,
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			Commission = 3m,
			StrategyId = strategy.Id.To<string>(),
			Security = security,
			Portfolio = portfolio,
			Time = DateTime.UtcNow,
		};

		// 1. order received as Pending
		strategy.OnConnectorOrderReceived(sub, order);
		strategy.OrderProcessor.IsTracked(order).AssertTrue();
		strategy.OrderProcessor.Orders.Count().AreEqual(1);
		strategy.RegisteredOrders.Count.AreEqual(0); // not registered yet

		// 2. order becomes Active → fires OnOrderRegistered
		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		strategy.RegisteredOrders.Count.AreEqual(1);
		strategy.RegisteredOrders[0].AreEqual(order);
		strategy.RegisteredOrders[0].TransactionId.AreEqual(1L);
		strategy.RegisteredOrders[0].Price.AreEqual(100m);
		strategy.RegisteredOrders[0].Volume.AreEqual(10m);
		strategy.RegisteredOrders[0].Side.AreEqual(Sides.Buy);
		strategy.OrderProcessor.Commission.AreEqual(3m);

		// 3. first trade arrives
		var trade1 = new MyTrade
		{
			Order = order,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = 100,
				TradePrice = 100m,
				TradeVolume = 6m,
				SecurityId = security.ToSecurityId(),
				ServerTime = DateTime.UtcNow,
			},
			Commission = 1.5m,
			Slippage = 0.2m,
		};

		strategy.OnTradeReceived(sub, trade1);

		strategy.ReceivedTrades.Count.AreEqual(1);
		strategy.ReceivedTrades[0].AreEqual(trade1);
		strategy.Trades.MyTrades.Count().AreEqual(1);
		strategy.Trades.Commission.AreEqual(1.5m);
		strategy.Trades.Slippage.AreEqual(0.2m);

		// 4. second trade arrives — fills remaining volume
		var trade2 = new MyTrade
		{
			Order = order,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = 101,
				TradePrice = 100.5m,
				TradeVolume = 4m,
				SecurityId = security.ToSecurityId(),
				ServerTime = DateTime.UtcNow,
			},
			Commission = 1m,
			Slippage = 0.1m,
		};

		strategy.OnTradeReceived(sub, trade2);

		strategy.ReceivedTrades.Count.AreEqual(2);
		strategy.ReceivedTrades[0].AreEqual(trade1);
		strategy.ReceivedTrades[1].AreEqual(trade2);
		strategy.Trades.MyTrades.Count().AreEqual(2);
		strategy.Trades.Commission.AreEqual(2.5m); // 1.5 + 1.0
		strategy.Trades.Slippage.AreEqual(0.3m); // 0.2 + 0.1

		// 5. duplicate trade is ignored
		strategy.OnTradeReceived(sub, trade1);
		strategy.ReceivedTrades.Count.AreEqual(2); // unchanged
		strategy.Trades.MyTrades.Count().AreEqual(2);
		strategy.Trades.Commission.AreEqual(2.5m);
	}

	[TestMethod]
	public void Composite_MultipleOrders_TrackedSeparately()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var order1 = new Order
		{
			TransactionId = 1,
			State = OrderStates.Pending,
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			Commission = 2m,
			StrategyId = strategy.Id.To<string>(),
			Security = security,
			Portfolio = portfolio,
			Time = DateTime.UtcNow,
		};

		var order2 = new Order
		{
			TransactionId = 2,
			State = OrderStates.Pending,
			Side = Sides.Sell,
			Price = 110,
			Volume = 5,
			Commission = 1m,
			StrategyId = strategy.Id.To<string>(),
			Security = security,
			Portfolio = portfolio,
			Time = DateTime.UtcNow,
		};

		// receive both as pending
		strategy.OnConnectorOrderReceived(sub, order1);
		strategy.OnConnectorOrderReceived(sub, order2);
		strategy.OrderProcessor.Orders.Count().AreEqual(2);

		// activate both
		order1.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order1);
		order2.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order2);

		strategy.RegisteredOrders.Count.AreEqual(2);
		strategy.RegisteredOrders[0].TransactionId.AreEqual(1L);
		strategy.RegisteredOrders[0].Side.AreEqual(Sides.Buy);
		strategy.RegisteredOrders[0].Price.AreEqual(100m);
		strategy.RegisteredOrders[1].TransactionId.AreEqual(2L);
		strategy.RegisteredOrders[1].Side.AreEqual(Sides.Sell);
		strategy.RegisteredOrders[1].Price.AreEqual(110m);
		strategy.OrderProcessor.Commission.AreEqual(3m); // 2 + 1

		// trade for order1 only
		var trade = new MyTrade
		{
			Order = order1,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = 200,
				TradePrice = 100m,
				TradeVolume = 10m,
				SecurityId = security.ToSecurityId(),
				ServerTime = DateTime.UtcNow,
			},
			Commission = 0.5m,
		};

		strategy.OnTradeReceived(sub, trade);

		strategy.ReceivedTrades.Count.AreEqual(1);
		strategy.ReceivedTrades[0].Order.TransactionId.AreEqual(1L);
		strategy.Trades.Commission.AreEqual(0.5m);
	}

	[TestMethod]
	public void Composite_Position_New()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };

		var sub = new Subscription(DataType.PositionChanges);
		strategy.Subscriptions.Subscribe(sub);

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var pos = new Position
		{
			Security = security,
			Portfolio = portfolio,
			CurrentValue = 50,
			LocalTime = DateTime.UtcNow,
		};

		// new position
		strategy.OnPositionReceived(sub, pos);

		strategy.NewPositions.Count.AreEqual(1);
		strategy.NewPositions[0].AreEqual(pos);
		strategy.NewPositions[0].CurrentValue.AreEqual(50m);
		strategy.NewPositions[0].Security.AreEqual(security);
		strategy.NewPositions[0].Portfolio.AreEqual(portfolio);
	}

	[TestMethod]
	public async Task Composite_BuyOnSignal_EndToEnd()
	{
		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new BuyOnSignalStrategy
		{
			Connector = connMock.Object,
			BuySignalPrice = 150m,
			TradeSecurity = security,
			TradePortfolio = portfolio,
		};

		// start strategy
		await strategy.StartAsync();
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);
		strategy.ProcessState.AreEqual(ProcessStates.Started);
		strategy.StateChanges.Count.AreEqual(1);

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var secId = security.ToSecurityId();

		// price below threshold — no order
		var msg1 = new Level1ChangeMessage
		{
			SecurityId = secId,
			ServerTime = DateTime.UtcNow,
			LocalTime = DateTime.UtcNow,
		};
		msg1.Add(Level1Fields.LastTradePrice, 120m);
		strategy.OnNewMessage(msg1, CancellationToken).GetAwaiter().GetResult();

		strategy.PriceUpdates.Count.AreEqual(1);
		strategy.PriceUpdates[0].Price.AreEqual(120m);
		connMock.Verify(c => c.RegisterOrder(It.IsAny<Order>()), Times.Never);

		// price at threshold — order placed
		var msg2 = new Level1ChangeMessage
		{
			SecurityId = secId,
			ServerTime = DateTime.UtcNow,
			LocalTime = DateTime.UtcNow,
		};
		msg2.Add(Level1Fields.LastTradePrice, 150m);
		strategy.OnNewMessage(msg2, CancellationToken).GetAwaiter().GetResult();

		strategy.PriceUpdates.Count.AreEqual(2);
		strategy.PriceUpdates[1].Price.AreEqual(150m);
		connMock.Verify(c => c.RegisterOrder(It.IsAny<Order>()), Times.Once);

		// simulate the connector updating the same order instance as pending
		var order = strategy.OrderProcessor.Orders.Single();
		order.State = OrderStates.Pending;
		connMock.Verify(c => c.RegisterOrder(order), Times.Once);

		strategy.OnConnectorOrderReceived(sub, order);
		strategy.OrderProcessor.IsTracked(order).AssertTrue();
		strategy.OrderProcessor.Orders.Count().AreEqual(1);

		// order activated
		order.State = OrderStates.Active;
		order.Commission = 2m;
		strategy.OnConnectorOrderReceived(sub, order);

		strategy.RegisteredOrders.Count.AreEqual(1);
		strategy.RegisteredOrders[0].Price.AreEqual(150m);
		strategy.RegisteredOrders[0].Volume.AreEqual(5m);
		strategy.RegisteredOrders[0].Side.AreEqual(Sides.Buy);
		strategy.OrderProcessor.Commission.AreEqual(2m);

		// trade fills the order
		var trade = new MyTrade
		{
			Order = order,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = 500,
				TradePrice = 150m,
				TradeVolume = 5m,
				SecurityId = secId,
				ServerTime = DateTime.UtcNow,
			},
			Commission = 0.75m,
			Slippage = 0.1m,
		};

		strategy.OnTradeReceived(sub, trade);

		// verify trade values
		strategy.ReceivedTrades.Count.AreEqual(1);
		strategy.ReceivedTrades[0].AreEqual(trade);
		strategy.Trades.MyTrades.Count().AreEqual(1);
		strategy.Trades.Commission.AreEqual(0.75m);
		strategy.Trades.Slippage.AreEqual(0.1m);

		var firstTrade = strategy.Trades.MyTrades.First();
		firstTrade.Order.TransactionId.AreEqual(42L);
		firstTrade.Order.Price.AreEqual(150m);
		firstTrade.Order.Volume.AreEqual(5m);
		firstTrade.Order.Side.AreEqual(Sides.Buy);

		// stop strategy
		await strategy.StopAsync();
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopping), CancellationToken);
		strategy.ProcessState.AreEqual(ProcessStates.Stopping);
		strategy.StateChanges.Count.AreEqual(2);
		strategy.StateChanges[0].AreEqual(ProcessStates.Started);
		strategy.StateChanges[1].AreEqual(ProcessStates.Stopping);
	}

	[TestMethod]
	public async Task Composite_ConnectorSwitch_UnsubscribesOld()
	{
		var conn1 = CreateMockConnector();
		var conn2 = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = conn1.Object };

		strategy.Connector = conn2.Object;

		strategy.Connector.AreEqual(conn2.Object);
		conn1.VerifyRemove(
			c => c.OrderReceived -= It.IsAny<Action<Subscription, Order>>(),
			Times.Once);

		// Cancel of an order owned on conn2 must route to conn2, never the detached conn1.
		await MarkStartedAsync(strategy, CancellationToken);
		var order = RegisterOwnActiveOrder(strategy, conn2);
		conn2.Invocations.Clear();

		strategy.CancelOrder(order);
		conn1.Verify(c => c.CancelOrder(It.IsAny<Order>()), Times.Never);
		conn2.Verify(c => c.CancelOrder(order), Times.Once);
	}

	[TestMethod]
	public void Composite_TradeFill_UpdatesPosition()
	{
		// When a trade fills an order, the strategy's Position should update automatically.
		// Currently PositionPipeline is a pass-through and doesn't compute positions from trades.

		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new BuyOnSignalStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
			Volume = 10,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		// register and activate an order
		var order = new Order
		{
			TransactionId = 1,
			State = OrderStates.Pending,
			StrategyId = strategy.Id.To<string>(),
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			Security = security,
			Portfolio = portfolio,
			Time = DateTime.UtcNow,
		};

		strategy.OnConnectorOrderReceived(sub, order);
		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		// fill the order with a trade
		var trade = new MyTrade
		{
			Order = order,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = 100,
				TradePrice = 100m,
				TradeVolume = 10m,
				SecurityId = security.ToSecurityId(),
				ServerTime = DateTime.UtcNow,
			},
		};

		strategy.OnTradeReceived(sub, trade);

		// position should be updated automatically from trade fill
		strategy.Position.AreEqual(10m);
	}

	[TestMethod]
	public void Composite_RoundTrip_TrackedFromTrades()
	{
		// Pins the whole round-trip path, not just where it ends: buying 5 opens the position to +5
		// and selling those 5 brings it back to 0, so the observed path must be 0 -> +5 -> 0.

		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new BuyOnSignalStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
			Volume = 5,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		// The strategy keeps no round-trip history, so the path is collected from the position
		// values reported while the fills are delivered, starting from the flat position.
		var observed = new List<decimal> { strategy.Position };
		var provider = (IPositionProvider)strategy;

		void Track(Position pos) => observed.Add(pos.CurrentValue ?? 0);

		provider.NewPosition += Track;
		provider.PositionChanged += Track;

		// buy order filled
		var buyOrder = new Order
		{
			TransactionId = 1, State = OrderStates.Pending,
			Side = Sides.Buy, Price = 100, Volume = 5,
			StrategyId = strategy.Id.To<string>(),
			Security = security, Portfolio = portfolio, Time = DateTime.UtcNow,
		};
		strategy.OnConnectorOrderReceived(sub, buyOrder);
		buyOrder.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, buyOrder);

		strategy.OnTradeReceived(sub, new MyTrade
		{
			Order = buyOrder,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks, TradeId = 1,
				TradePrice = 100m, TradeVolume = 5m,
				SecurityId = security.ToSecurityId(), ServerTime = DateTime.UtcNow,
			},
		});

		// One buy of 5 lots and nothing against it: the position stands at +5 before the closing order.
		strategy.Position.AreEqual(5m);

		// sell order filled — closes the position
		var sellOrder = new Order
		{
			TransactionId = 2, State = OrderStates.Pending,
			Side = Sides.Sell, Price = 110, Volume = 5,
			StrategyId = strategy.Id.To<string>(),
			Security = security, Portfolio = portfolio, Time = DateTime.UtcNow,
		};
		strategy.OnConnectorOrderReceived(sub, sellOrder);
		sellOrder.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, sellOrder);

		strategy.OnTradeReceived(sub, new MyTrade
		{
			Order = sellOrder,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks, TradeId = 2,
				TradePrice = 110m, TradeVolume = 5m,
				SecurityId = security.ToSecurityId(), ServerTime = DateTime.UtcNow,
			},
		});

		// 5 bought then 5 sold leaves nothing open.
		strategy.Position.AreEqual(0m);

		provider.NewPosition -= Track;
		provider.PositionChanged -= Track;

		// The same value can be reported more than once (order activation, blocked-volume updates);
		// what the round trip is about is the values the position took, in order.
		var path = observed.Where((v, i) => i == 0 || observed[i - 1] != v).ToArray();

		path.Length.AreEqual(3);
		path[0].AreEqual(0m);
		path[1].AreEqual(5m);
		path[2].AreEqual(0m);
	}

	[TestMethod]
	public void Composite_PositionReceived_DetectsNewVsChanged()
	{
		// PositionPipeline should detect new vs changed positions.
		// Currently OnPositionReceived always passes isNew: true.

		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new BuyOnSignalStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.PositionChanges);
		strategy.Subscriptions.Subscribe(sub);

		var pos = new Position
		{
			Security = security,
			Portfolio = portfolio,
			CurrentValue = 50,
			LocalTime = DateTime.UtcNow,
		};

		// first time — should be new
		strategy.OnPositionReceived(sub, pos);
		strategy.NewPositions.Count.AreEqual(1);
		strategy.ChangedPositions.Count.AreEqual(0);

		// second time same security+portfolio — should be changed, not new
		pos.CurrentValue = 60;
		strategy.OnPositionReceived(sub, pos);
		strategy.NewPositions.Count.AreEqual(1);
		strategy.ChangedPositions.Count.AreEqual(1);
	}

	[TestMethod]
	public void Composite_OrderFiltering_OnlyOwnOrdersTracked()
	{
		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new BuyOnSignalStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		// register our own order via strategy
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>()));
		var ownOrder = strategy.CreateOrder(Sides.Buy, 100m, 5m);
		strategy.RegisterOrder(ownOrder);

		// simulate foreign order from another strategy/system
		var foreignOrder = new Order
		{
			TransactionId = 999,
			State = OrderStates.Active,
			Side = Sides.Sell,
			Price = 200,
			Volume = 100,
			Security = security,
			Portfolio = portfolio,
			Time = DateTime.UtcNow,
		};

		strategy.OnConnectorOrderReceived(sub, foreignOrder);

		// foreign order should NOT be tracked
		strategy.OrderProcessor.IsTracked(foreignOrder).AssertFalse();
	}

	[TestMethod]
	public void AForeignOrderDoesNotChangeTheStrategyPosition()
	{
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		using var strategy = new BuyOnSignalStrategy
		{
			Connector = CreateMockConnector().Object,
			Security = security,
			Portfolio = portfolio,
		};
		var subscription = strategy.OrderLookup;
		strategy.Subscriptions.Subscribe(subscription);

		var ownOrder = new Order
		{
			TransactionId = 1,
			State = OrderStates.Active,
			Side = Sides.Buy,
			Price = 100m,
			Volume = 5m,
			Balance = 3m,
			Security = security,
			Portfolio = portfolio,
			UserOrderId = strategy.Id.To<string>(),
			Time = DateTime.UtcNow,
		};
		strategy.OnConnectorOrderReceived(subscription, ownOrder);
		AreEqual(2m, strategy.Position);

		var foreignOrder = new Order
		{
			TransactionId = 2,
			State = OrderStates.Active,
			Side = Sides.Sell,
			Price = 100m,
			Volume = 10m,
			Balance = 4m,
			Security = security,
			Portfolio = portfolio,
			UserOrderId = Guid.NewGuid().To<string>(),
			Time = DateTime.UtcNow,
		};
		strategy.OnConnectorOrderReceived(subscription, foreignOrder);

		IsFalse(strategy.OrderProcessor.IsTracked(foreignOrder));
		AreEqual(2m, strategy.Position);
	}

	public enum ForeignOrderIdentifiers
	{
		Missing,
		ForeignStrategy,
		ConflictingIdentifiers,
	}

	[TestMethod]
	[DataRow(ForeignOrderIdentifiers.Missing)]
	[DataRow(ForeignOrderIdentifiers.ForeignStrategy)]
	[DataRow(ForeignOrderIdentifiers.ConflictingIdentifiers)]
	public void AForeignPendingOrderDoesNotAffectStrategyAccounting(ForeignOrderIdentifiers identifiers)
	{
		var connector = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		using var strategy = new Strategy { Connector = connector.Object, Security = security, Portfolio = portfolio };
		var subscription = strategy.OrderLookup;
		strategy.Subscriptions.Subscribe(subscription);
		var received = new List<Order>();
		strategy.OrderReceived += (_, order) => received.Add(order);

		var order = CreateNewFeatureOrder(null, security, portfolio, Sides.Sell, 100m, 10m, txId: 1);
		order.Balance = order.Volume;

		if (identifiers != ForeignOrderIdentifiers.Missing)
			order.StrategyId = Guid.NewGuid().To<string>();

		if (identifiers == ForeignOrderIdentifiers.ConflictingIdentifiers)
			order.UserOrderId = strategy.Id.To<string>();

		connector.Raise(c => c.OrderReceived += null, subscription, order);
		order.State = OrderStates.Active;
		order.Balance = 7m;
		connector.Raise(c => c.OrderReceived += null, subscription, order);

		var trade = CreateNewFeatureTrade(order, tradeId: 1, price: 100m, volume: 3m);
		trade.Commission = 2m;
		connector.Raise(c => c.OwnTradeReceived += null, subscription, trade);

		AreEqual(0m, strategy.Position);
		IsNull(strategy.GetPositionValue(security, portfolio));
		IsFalse(strategy.OrderProcessor.IsTracked(order));
		IsFalse(strategy.Trades.MyTrades.Any());
		IsNull(strategy.Trades.Commission);
		AreEqual(7m, order.Balance);
		AreEqual(0, received.Count);
	}

	[TestMethod]
	public void SharedConnectorOnlyTriggersTheOwnersOrderHookAndRule()
	{
		var connector = CreateMockConnector();
		using var owner = new BuyOnSignalStrategy { Connector = connector.Object };
		using var other = new BuyOnSignalStrategy { Connector = connector.Object };
		owner.Subscriptions.Subscribe(owner.OrderLookup);
		other.Subscriptions.Subscribe(other.OrderLookup);
		var triggered = new List<Strategy>();
		owner.WhenOrderReceived().Do(_ => triggered.Add(owner)).Apply(owner);
		other.WhenOrderReceived().Do(_ => triggered.Add(other)).Apply(other);

		var order = CreateNewFeatureOrder(owner, CreateSecurity(), CreatePortfolio(), Sides.Buy, 100m, 1m, 1);
		connector.Raise(c => c.OrderReceived += null, other.OrderLookup, order);
		connector.Raise(c => c.OrderReceived += null, owner.OrderLookup, order);

		AreSame(order, owner.ReceivedOrders.Single());
		AreEqual(0, other.ReceivedOrders.Count);
		AreSame(owner, triggered.Single());
	}

	[TestMethod]
	public void SharedConnectorOnlyReportsFailuresToTheOrderOwner()
	{
		var connector = CreateMockConnector();
		using var owner = new Strategy { Connector = connector.Object };
		using var other = new Strategy { Connector = connector.Object };
		var failure = new OrderFail
		{
			Order = CreateNewFeatureOrder(owner, CreateSecurity(), CreatePortfolio(), Sides.Sell, 100m, 1m, 1),
			Error = new InvalidOperationException("Rejected"),
		};

		foreach (var strategy in new[] { owner, other })
		{
			var subscription = strategy.OrderLookup;
			strategy.Subscriptions.Subscribe(subscription);
			var reports = new List<OrderFail>();
			strategy.OrderRegisterFailReceived += (_, fail) => reports.Add(fail);
			strategy.OrderEditFailReceived += (_, fail) => reports.Add(fail);
			strategy.OrderCancelFailReceived += (_, fail) => reports.Add(fail);

			connector.Raise(c => c.OrderRegisterFailReceived += null, subscription, failure);
			connector.Raise(c => c.OrderEditFailReceived += null, subscription, failure);
			connector.Raise(c => c.OrderCancelFailReceived += null, subscription, failure);

			AreEqual(strategy == owner ? 3 : 0, reports.Count);
			IsTrue(reports.All(f => f == failure));
		}
	}

	[TestMethod]
	public void SharedConnectorFiltersTransactionNotificationsButKeepsMarketData()
	{
		var connector = CreateMockConnector();
		using var strategy = new Strategy { Connector = connector.Object };
		using var other = new Strategy { Connector = connector.Object };
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var orders = strategy.OrderLookup;
		var ticks = new Subscription(DataType.Ticks, security);
		strategy.Subscriptions.Subscribe(orders);
		strategy.Subscriptions.Subscribe(ticks);

		var notifications = new List<object>();
		strategy.SubscriptionReceived += (_, item) => notifications.Add(item);

		var own = CreateNewFeatureOrder(strategy, security, portfolio, Sides.Buy, 100m, 1m, 1);
		var foreign = CreateNewFeatureOrder(other, security, portfolio, Sides.Buy, 100m, 1m, 2);
		var trade = CreateNewFeatureTrade(own, 1, 100m, 1m);
		var failure = new OrderFail { Order = own };
		var tick = trade.Trade;

		connector.Raise(c => c.OrderReceived += null, orders, own);
		connector.Raise(c => c.SubscriptionReceived += null, orders, own);
		connector.Raise(c => c.SubscriptionReceived += null, orders, foreign);
		connector.Raise(c => c.SubscriptionReceived += null, orders, trade);
		connector.Raise(c => c.SubscriptionReceived += null, orders, CreateNewFeatureTrade(foreign, 2, 100m, 1m));
		connector.Raise(c => c.SubscriptionReceived += null, orders, new OrderFail { Order = foreign });
		connector.Raise(c => c.SubscriptionReceived += null, orders, failure);
		connector.Raise(c => c.SubscriptionReceived += null, ticks, tick);

		CollectionAssert.AreEqual(new object[] { own, trade, failure, tick }, notifications);
	}

	[TestMethod]
	public void SharedConnectorIgnoresPositionsTaggedForAnotherStrategy()
	{
		var connector = CreateMockConnector();
		using var strategy = new BuyOnSignalStrategy { Connector = connector.Object };
		using var other = new Strategy { Connector = connector.Object };
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var subscription = strategy.PortfolioLookup;
		strategy.Subscriptions.Subscribe(subscription);
		var notifications = new List<object>();
		strategy.SubscriptionReceived += (_, item) => notifications.Add(item);

		Position Publish(Strategy owner)
		{
			var position = new Position { Security = security, Portfolio = portfolio, StrategyId = owner.Id.To<string>(), CurrentValue = 10m };
			connector.Raise(c => c.PositionReceived += null, subscription, position);
			connector.Raise(c => c.SubscriptionReceived += null, subscription, position);
			return position;
		}

		Publish(other);
		var own = Publish(strategy);
		AreSame(own, strategy.NewPositions.Single());
		AreEqual(0, strategy.ChangedPositions.Count);
		AreSame(own, notifications.Single());
	}

	[TestMethod]
	public async Task InterleavedConnectorOrdersStayWithTheirStrategyAndInstrument()
	{
		var connector = CreateMockConnector();
		var first = CreateSecurity("AAA@NYSE");
		var second = CreateSecurity("BBB@NYSE");
		var portfolio = CreatePortfolio();
		using var strategy = new Strategy { Connector = connector.Object, Security = first, Portfolio = portfolio };
		using var otherStrategy = new Strategy { Connector = connector.Object, Security = first, Portfolio = portfolio };
		await MarkStartedAsync(strategy, CancellationToken);
		await MarkStartedAsync(otherStrategy, CancellationToken);
		var subscription = strategy.OrderLookup;
		var otherSubscription = otherStrategy.OrderLookup;
		var received = new List<long>();
		var otherReceived = new List<long>();
		strategy.OrderReceived += (_, order) => received.Add(order.TransactionId);
		otherStrategy.OrderReceived += (_, order) => otherReceived.Add(order.TransactionId);

		void PublishOrder(Order order)
		{
			connector.Raise(c => c.OrderReceived += null, subscription, order);
			connector.Raise(c => c.OrderReceived += null, otherSubscription, order);
		}

		void PublishTrade(MyTrade trade)
		{
			connector.Raise(c => c.OwnTradeReceived += null, subscription, trade);
			connector.Raise(c => c.OwnTradeReceived += null, otherSubscription, trade);
		}

		Order OpenOrder(Strategy owner, Security security, Sides side, decimal price, decimal volume, long transactionId)
		{
			var order = CreateNewFeatureOrder(owner, security, portfolio, side, price, volume, transactionId);
			order.State = OrderStates.Active;
			order.Balance = volume;
			order.UserOrderId = $"client-{transactionId}";
			PublishOrder(order);
			return order;
		}

		var firstOrder = OpenOrder(strategy, first, Sides.Buy, 100m, 10m, 1);
		var secondOrder = OpenOrder(strategy, second, Sides.Sell, 200m, 6m, 2);
		var otherOrder = OpenOrder(otherStrategy, first, Sides.Sell, 100m, 5m, 3);
		var firstTrade = CreateNewFeatureTrade(firstOrder, tradeId: 1, price: 100m, volume: 4m);
		var secondTrade = CreateNewFeatureTrade(secondOrder, tradeId: 1, price: 200m, volume: 3m);

		PublishTrade(firstTrade);
		AreEqual(4m, strategy.GetPositionValue(first, portfolio));
		AreEqual(0m, strategy.GetPositionValue(second, portfolio));
		PublishTrade(CreateNewFeatureTrade(otherOrder, tradeId: 3, price: 100m, volume: 2m));
		PublishTrade(secondTrade);
		PublishOrder(firstOrder);
		PublishTrade(firstTrade);

		AreEqual(4m, firstTrade.Position);
		AreEqual(-3m, secondTrade.Position);
		AreEqual(6m, firstOrder.Balance);
		AreEqual(3m, secondOrder.Balance);
		AreEqual(4m, strategy.Position);
		AreEqual(-3m, strategy.GetPositionValue(second, portfolio));
		AreEqual(-2m, otherStrategy.Position);
		AreEqual(2, strategy.Trades.MyTrades.Count());
		AreEqual(1, otherStrategy.Trades.MyTrades.Count());

		Order RegisterClosingOrder(Security security, Sides side, decimal price, decimal volume, long transactionId)
		{
			var order = strategy.CreateOrder(side, price, volume, security);
			order.TransactionId = transactionId;
			strategy.RegisterOrder(order);
			connector.Verify(c => c.RegisterOrder(order), Times.Once());
			order.State = OrderStates.Active;
			order.Balance = volume;
			PublishOrder(order);
			return order;
		}

		strategy.TradingMode = StrategyTradingModes.ReducePositionOnly;
		var firstClose = RegisterClosingOrder(first, Sides.Sell, 105m, 1m, 4);
		var secondClose = RegisterClosingOrder(second, Sides.Buy, 190m, 2m, 5);
		PublishTrade(CreateNewFeatureTrade(secondClose, tradeId: 2, price: 190m, volume: 2m));
		AreEqual(4m, strategy.GetPositionValue(first, portfolio));
		AreEqual(20m, strategy.PnLManager.RealizedPnL);
		PublishTrade(CreateNewFeatureTrade(firstClose, tradeId: 2, price: 105m, volume: 1m));

		AreEqual(3m, strategy.PositionsList[(first.ToSecurityId(), portfolio.Name)]);
		AreEqual(-1m, strategy.PositionsList[(second.ToSecurityId(), portfolio.Name)]);
		AreEqual(2, strategy.PositionsList.Count);
		AreEqual(25m, strategy.PnLManager.RealizedPnL);
		AreEqual(-2m, otherStrategy.Position);
		AreEqual(0m, otherStrategy.PnLManager.RealizedPnL);
		CollectionAssert.AreEqual(new long[] { 1, 2, 1, 4, 5 }, received);
		CollectionAssert.AreEqual(new long[] { 3 }, otherReceived);

		// Neither explicit commands nor a batch may touch the other strategy's order.
		ThrowsExactly<ArgumentException>(() => strategy.CancelOrder(otherOrder));
		ThrowsExactly<ArgumentException>(() => strategy.EditOrder(otherOrder, new Order()));
		ThrowsExactly<ArgumentException>(() => strategy.ReRegisterOrder(otherOrder, new Order()));
		strategy.CancelActiveOrders();
		connector.Verify(c => c.CancelOrder(firstOrder), Times.Once);
		connector.Verify(c => c.CancelOrder(secondOrder), Times.Once);
		connector.Verify(c => c.CancelOrder(otherOrder), Times.Never);
	}

	[TestMethod]
	public void Composite_PnL_UpdatesOnPositionChange()
	{
		// When position changes from trades, PnL should be recalculated.
		// Currently PnLManager only processes market data, not position changes.

		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new BuyOnSignalStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		// buy at 100
		var buyOrder = new Order
		{
			TransactionId = 1, State = OrderStates.Pending,
			Side = Sides.Buy, Price = 100, Volume = 10,
			StrategyId = strategy.Id.To<string>(),
			Security = security, Portfolio = portfolio, Time = DateTime.UtcNow,
		};
		strategy.OnConnectorOrderReceived(sub, buyOrder);
		buyOrder.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, buyOrder);

		strategy.OnTradeReceived(sub, new MyTrade
		{
			Order = buyOrder,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks, TradeId = 1,
				TradePrice = 100m, TradeVolume = 10m,
				SecurityId = security.ToSecurityId(), ServerTime = DateTime.UtcNow,
			},
		});

		// sell at 110 — should produce realized PnL
		var sellOrder = new Order
		{
			TransactionId = 2, State = OrderStates.Pending,
			Side = Sides.Sell, Price = 110, Volume = 10,
			StrategyId = strategy.Id.To<string>(),
			Security = security, Portfolio = portfolio, Time = DateTime.UtcNow,
		};
		strategy.OnConnectorOrderReceived(sub, sellOrder);
		sellOrder.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, sellOrder);

		strategy.OnTradeReceived(sub, new MyTrade
		{
			Order = sellOrder,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks, TradeId = 2,
				TradePrice = 110m, TradeVolume = 10m,
				SecurityId = security.ToSecurityId(), ServerTime = DateTime.UtcNow,
			},
		});

		// PnL should reflect realized profit from the round trip
		var pnl = strategy.PnLManager.RealizedPnL;
		pnl.AssertEqual(100m);
	}

	[TestMethod]
	public void Composite_RiskRule_StopsOnPositionLimit()
	{
		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new BuyOnSignalStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		strategy.RiskManager.Rules.Add(new RiskPositionSizeRule
		{
			Position = 10m,
			Action = RiskActions.StopTrading,
		});

		var positionSub = new Subscription(DataType.PositionChanges);
		strategy.Subscriptions.Subscribe(positionSub);
		strategy.OnPositionReceived(positionSub, new Position
		{
			Security = security,
			Portfolio = portfolio,
			CurrentValue = 10m,
			LocalTime = DateTime.UtcNow,
		});

		var order = strategy.CreateOrder(Sides.Buy, 100m, 1m);
		strategy.RegisterOrder(order);

		connMock.Verify(c => c.RegisterOrder(It.IsAny<Order>()), Times.Never);
		strategy.OrderProcessor.IsTracked(order).AssertFalse();
	}

	[TestMethod]
	public void PositionReceived_WithoutRiskRules_DoesNotConsultTheRiskManager()
	{
		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var riskManager = new Mock<IRiskManager>();
		riskManager.SetupGet(r => r.Rules).Returns(new CachedSynchronizedList<IRiskRule>());

		var strategy = new BuyOnSignalStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
			RiskManager = riskManager.Object,
		};

		var positionSub = new Subscription(DataType.PositionChanges);
		strategy.Subscriptions.Subscribe(positionSub);
		strategy.OnPositionReceived(positionSub, new Position
		{
			Security = security,
			Portfolio = portfolio,
			CurrentValue = 10m,
			LocalTime = DateTime.UtcNow,
		});

		riskManager.Verify(r => r.ProcessRules(It.IsAny<PositionChangeMessage>()), Times.Never());
	}

	/// <summary>
	/// A strategy without a connector still provides UTC time, preserving the time-provider contract
	/// used by callers before a live or historical connector is assigned.
	/// </summary>
	[TestMethod]
	public void CurrentTimeWithoutAConnector_FallsBackToUtcClock()
	{
		var before = DateTime.UtcNow;
		var strategy = new Strategy();

		strategy.Connector.AssertNull("the strategy under test is deliberately unconnected");

		var currentTime = strategy.CurrentTime;
		var after = DateTime.UtcNow;

		(currentTime >= before && currentTime <= after).AssertTrue(
			$"expected a UTC clock value between {before:O} and {after:O}, got {currentTime:O}");
	}

	#endregion

	#region StartProtection tests

	[TestMethod]
	public async Task StartProtection_LocalStop_ActivatesOnPriceChange()
	{
		var connMock = CreateMockConnector();
		var registeredOrders = new List<Order>();
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>()))
			.Callback<Order>(o => registeredOrders.Add(o));

		var security = CreateSecurity();
		security.PriceStep = 0.01m;
		var portfolio = CreatePortfolio();

		var strategy = new BuyOnSignalStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};
		await MarkStartedAsync(strategy, CancellationToken);

		// Configure local stop protection: 5% stop loss
		strategy.StartProtection(
			new Unit(), new Unit(5, UnitTypes.Percent),
			isLocalStop: true);

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		// Create and fill a buy order at price 100
		var order = new Order
		{
			TransactionId = 1,
			State = OrderStates.Pending,
			StrategyId = strategy.Id.To<string>(),
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			Security = security,
			Portfolio = portfolio,
			Time = DateTime.UtcNow,
		};

		strategy.OnConnectorOrderReceived(sub, order);
		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		var trade = new MyTrade
		{
			Order = order,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = 1,
				TradePrice = 100m,
				TradeVolume = 10m,
				SecurityId = security.ToSecurityId(),
				ServerTime = DateTime.UtcNow,
			},
		};

		strategy.OnTradeReceived(sub, trade);

		// Position should be 10
		strategy.Position.AreEqual(10m);

		// Now simulate price drop to 94 (6% drop, below 5% stop)
		var secId = security.ToSecurityId();
		var l1 = new Level1ChangeMessage
		{
			SecurityId = secId,
			ServerTime = DateTime.UtcNow,
			LocalTime = DateTime.UtcNow,
		}.TryAdd(Level1Fields.LastTradePrice, 94m);

		await strategy.Engine.OnMessageAsync(l1, CancellationToken);

		// The stop should have activated — a sell protective order should be registered
		IsTrue(registeredOrders.Count > 0,
			"Stop loss should generate a protective order when price drops below threshold");

		// The last registered order should be a sell to close position
		var protectiveOrder = registeredOrders.Last();
		protectiveOrder.Side.AreEqual(Sides.Sell);
	}

	[TestMethod]
	public async Task StartProtection_NoEffect_WhenNotConfigured()
	{
		var connMock = CreateMockConnector();
		var registeredOrders = new List<Order>();
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>()))
			.Callback<Order>(o => registeredOrders.Add(o));

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new BuyOnSignalStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		// Do NOT call StartProtection

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var order = new Order
		{
			TransactionId = 1,
			State = OrderStates.Pending,
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			Security = security,
			Portfolio = portfolio,
			Time = DateTime.UtcNow,
		};

		strategy.OnConnectorOrderReceived(sub, order);
		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		strategy.OnTradeReceived(sub, new MyTrade
		{
			Order = order,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = 1,
				TradePrice = 100m,
				TradeVolume = 10m,
				SecurityId = security.ToSecurityId(),
				ServerTime = DateTime.UtcNow,
			},
		});

		// Simulate price drop — should NOT generate any protective orders
		var secId = security.ToSecurityId();
		var l1 = new Level1ChangeMessage
		{
			SecurityId = secId,
			ServerTime = DateTime.UtcNow,
			LocalTime = DateTime.UtcNow,
		}.TryAdd(Level1Fields.LastTradePrice, 50m);

		await strategy.Engine.OnMessageAsync(l1, CancellationToken);

		// No protective orders should have been registered
		AreEqual(0, registeredOrders.Count,
			"Without StartProtection, no protective orders should be generated");
	}

	[TestMethod]
	public async Task StartProtection_Reset_ClearsProtection()
	{
		var connMock = CreateMockConnector();
		var registeredOrders = new List<Order>();
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>()))
			.Callback<Order>(o => registeredOrders.Add(o));

		var security = CreateSecurity();
		security.PriceStep = 0.01m;
		var portfolio = CreatePortfolio();

		var strategy = new BuyOnSignalStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		// Configure protection
		strategy.StartProtection(
			new Unit(), new Unit(5, UnitTypes.Percent),
			isLocalStop: true);

		// Reset should clear protection state
		strategy.Reset();

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		// After reset, new trades should NOT trigger protection
		var order = new Order
		{
			TransactionId = 1,
			State = OrderStates.Pending,
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			Security = security,
			Portfolio = portfolio,
			Time = DateTime.UtcNow,
		};

		strategy.OnConnectorOrderReceived(sub, order);
		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		strategy.OnTradeReceived(sub, new MyTrade
		{
			Order = order,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = 1,
				TradePrice = 100m,
				TradeVolume = 10m,
				SecurityId = security.ToSecurityId(),
				ServerTime = DateTime.UtcNow,
			},
		});

		var secId = security.ToSecurityId();
		var l1 = new Level1ChangeMessage
		{
			SecurityId = secId,
			ServerTime = DateTime.UtcNow,
			LocalTime = DateTime.UtcNow,
		}.TryAdd(Level1Fields.LastTradePrice, 80m);

		await strategy.Engine.OnMessageAsync(l1, CancellationToken);

		AreEqual(0, registeredOrders.Count,
			"After Reset(), protection should be cleared and no protective orders generated");
	}

	[TestMethod]
	public async Task StartProtection_TrailingStop_AdjustsPrice()
	{
		var connMock = CreateMockConnector();
		var registeredOrders = new List<Order>();
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>()))
			.Callback<Order>(o => registeredOrders.Add(o));

		var security = CreateSecurity();
		security.PriceStep = 0.01m;
		var portfolio = CreatePortfolio();

		var strategy = new BuyOnSignalStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};
		await MarkStartedAsync(strategy, CancellationToken);

		// Configure trailing stop: 5% trailing stop loss
		strategy.StartProtection(
			new Unit(), new Unit(5, UnitTypes.Percent),
			isStopTrailing: true,
			isLocalStop: true);

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		// Buy at 100
		var order = new Order
		{
			TransactionId = 1,
			State = OrderStates.Pending,
			StrategyId = strategy.Id.To<string>(),
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			Security = security,
			Portfolio = portfolio,
			Time = DateTime.UtcNow,
		};

		strategy.OnConnectorOrderReceived(sub, order);
		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		strategy.OnTradeReceived(sub, new MyTrade
		{
			Order = order,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = 1,
				TradePrice = 100m,
				TradeVolume = 10m,
				SecurityId = security.ToSecurityId(),
				ServerTime = DateTime.UtcNow,
			},
		});

		var secId = security.ToSecurityId();

		// Price goes up to 110 — trailing stop should trail up
		await strategy.Engine.OnMessageAsync(new Level1ChangeMessage
		{
			SecurityId = secId,
			ServerTime = DateTime.UtcNow,
			LocalTime = DateTime.UtcNow,
		}.TryAdd(Level1Fields.LastTradePrice, 110m), CancellationToken);

		// No stop triggered yet
		AreEqual(0, registeredOrders.Count,
			"Price moving up should not trigger stop");

		// Price drops to 104 (5.5% from high of 110) — below 5% trailing
		await strategy.Engine.OnMessageAsync(new Level1ChangeMessage
		{
			SecurityId = secId,
			ServerTime = DateTime.UtcNow,
			LocalTime = DateTime.UtcNow,
		}.TryAdd(Level1Fields.LastTradePrice, 104m), CancellationToken);

		IsTrue(registeredOrders.Count > 0,
			"Trailing stop should activate when price drops 5% from high");

		var protectiveOrder = registeredOrders.Last();
		protectiveOrder.Side.AreEqual(Sides.Sell);
	}

	#endregion

	#region CancelOrder guard tests

	// Register a tracked, own, active order on a started strategy so it can be the subject of a CancelOrder.
	private static Order RegisterOwnActiveOrder(Strategy strategy, Mock<IConnector> connMock, long transactionId = 1)
	{
		var order = new Order
		{
			TransactionId = transactionId,
			Side = Sides.Buy,
			Price = 100,
			Volume = 10,
			State = OrderStates.Active,
			Security = CreateSecurity(),
			Portfolio = CreatePortfolio(),
		};

		strategy.RegisterOrder(order);
		strategy.OrderProcessor.IsTracked(order).AssertTrue();
		return order;
	}

	[TestMethod]
	public void CancelOrder_NotStarted_DoesNotReachConnector()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };

		// ProcessState is Stopped (not Started): the state guard must turn the cancel into a no-op.
		var order = new Order { TransactionId = 1, State = OrderStates.Active };

		strategy.CancelOrder(order);

		connMock.Verify(c => c.CancelOrder(It.IsAny<Order>()), Times.Never);
	}

	[TestMethod]
	public async Task CancelOrder_Null_Throws()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };
		await MarkStartedAsync(strategy, CancellationToken);

		ThrowsExactly<ArgumentNullException>(() => strategy.CancelOrder(null));
	}

	[TestMethod]
	public async Task CancelOrder_TradingDisabled_DoesNotReachConnector()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };
		await MarkStartedAsync(strategy, CancellationToken);

		var order = RegisterOwnActiveOrder(strategy, connMock);
		connMock.Invocations.Clear();

		// Disabled trading mode must block cancellation just like it blocks registration.
		strategy.TradingMode = StrategyTradingModes.Disabled;
		strategy.CancelOrder(order);

		connMock.Verify(c => c.CancelOrder(It.IsAny<Order>()), Times.Never);
	}

	[TestMethod]
	public async Task CancelOrder_UnregisteredOrder_Throws()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };
		await MarkStartedAsync(strategy, CancellationToken);

		// An order the strategy never registered is not owned: cancelling it must throw.
		var foreign = new Order { TransactionId = 999, State = OrderStates.Active };

		ThrowsExactly<ArgumentException>(() => strategy.CancelOrder(foreign));
		connMock.Verify(c => c.CancelOrder(It.IsAny<Order>()), Times.Never);
	}

	[TestMethod]
	public async Task CancelOrder_DifferentReferenceWithSameTransactionId_Throws()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };
		await MarkStartedAsync(strategy, CancellationToken);

		var tracked = RegisterOwnActiveOrder(strategy, connMock);
		var duplicate = new Order
		{
			TransactionId = tracked.TransactionId,
			State = tracked.State,
		};
		connMock.Invocations.Clear();

		ThrowsExactly<ArgumentException>(() => strategy.CancelOrder(duplicate));
		connMock.Verify(c => c.CancelOrder(It.IsAny<Order>()), Times.Never);
	}

	[TestMethod]
	public async Task CancelOrder_CalledTwice_ReachesConnectorOnce()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };
		await MarkStartedAsync(strategy, CancellationToken);

		var order = RegisterOwnActiveOrder(strategy, connMock);
		connMock.Invocations.Clear();

		// The second cancel of the same order is a duplicate and must be deduplicated (IsCanceled flag).
		strategy.CancelOrder(order);
		strategy.CancelOrder(order);

		connMock.Verify(c => c.CancelOrder(order), Times.Once);
	}

	[TestMethod]
	public async Task EditOrder_DifferentReferenceWithSameTransactionId_ThrowsBeforeProcessingChanges()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };
		await MarkStartedAsync(strategy, CancellationToken);

		var tracked = RegisterOwnActiveOrder(strategy, connMock);
		var duplicate = new Order
		{
			TransactionId = tracked.TransactionId,
			State = tracked.State,
			Security = tracked.Security,
			Portfolio = tracked.Portfolio,
			Side = tracked.Side,
			Price = tracked.Price,
			Volume = tracked.Volume,
			Type = tracked.Type,
		};
		var changes = new Order
		{
			Side = Sides.Sell,
			Price = tracked.Price + 1,
			Volume = tracked.Volume,
			Type = tracked.Type,
		};
		connMock.Invocations.Clear();

		ThrowsExactly<ArgumentException>(() => strategy.EditOrder(duplicate, changes));

		connMock.Verify(c => c.EditOrder(It.IsAny<Order>(), It.IsAny<Order>()), Times.Never);
		strategy.OrderProcessor.IsTracked(changes).AssertFalse();
		changes.TransactionId.AssertEqual(0);
		changes.State.AssertEqual(OrderStates.None);
		changes.Security.AssertNull();
		changes.Portfolio.AssertNull();
		changes.Comment.IsEmpty().AssertTrue();
		changes.UserOrderId.IsEmpty().AssertTrue();
		changes.StrategyId.IsEmpty().AssertTrue();
	}

	[TestMethod]
	public async Task ReRegisterOrder_DifferentReferenceWithSameTransactionId_ThrowsBeforePreparingReplacement()
	{
		var connMock = CreateMockConnector();
		var strategy = new BuyOnSignalStrategy { Connector = connMock.Object };
		await MarkStartedAsync(strategy, CancellationToken);

		var tracked = RegisterOwnActiveOrder(strategy, connMock);
		strategy.Security = tracked.Security;
		strategy.Portfolio = tracked.Portfolio;

		var duplicate = new Order
		{
			TransactionId = tracked.TransactionId,
			State = tracked.State,
			Security = tracked.Security,
			Portfolio = tracked.Portfolio,
			Side = tracked.Side,
			Price = tracked.Price,
			Volume = tracked.Volume,
			Type = tracked.Type,
		};
		var replacement = new Order
		{
			Side = Sides.Sell,
			Price = tracked.Price + 1,
			Volume = tracked.Volume,
			Type = tracked.Type,
		};
		connMock.Invocations.Clear();

		ThrowsExactly<ArgumentException>(() => strategy.ReRegisterOrder(duplicate, replacement));

		connMock.Verify(c => c.ReRegisterOrder(It.IsAny<Order>(), It.IsAny<Order>()), Times.Never);
		strategy.OrderProcessor.IsTracked(replacement).AssertFalse();
		replacement.TransactionId.AssertEqual(0);
		replacement.State.AssertEqual(OrderStates.None);
		replacement.Security.AssertNull();
		replacement.Portfolio.AssertNull();
		replacement.Comment.IsEmpty().AssertTrue();
		replacement.UserOrderId.IsEmpty().AssertTrue();
		replacement.StrategyId.IsEmpty().AssertTrue();
	}

	#endregion

	#region IndicatorSource

	// An indicator added with no Source of its own inherits the strategy's; one that names a Source keeps it.

	[TestMethod]
	public void IndicatorSource_NullSource_InheritsStrategyDefault()
	{
		var strategy = new Strategy { IndicatorSource = Level1Fields.BestBidPrice };

		var indicator = new SimpleMovingAverage();
		IsNull(indicator.Source);

		strategy.Indicators.TryAdd(indicator);

		indicator.Source.AreEqual(Level1Fields.BestBidPrice);
	}

	[TestMethod]
	public void IndicatorSource_NonNullSource_IsLeftAlone()
	{
		var strategy = new Strategy { IndicatorSource = Level1Fields.BestBidPrice };

		var indicator = new SimpleMovingAverage { Source = Level1Fields.BestAskPrice };

		strategy.Indicators.TryAdd(indicator);

		indicator.Source.AreEqual(Level1Fields.BestAskPrice);
	}

	#endregion

	#region Decomposed-only new features (PositionsList, target-position API, sub-object event ordering, PnLReceived2)

	// Features only the decomposed Strategy exposes (so not comparable in the equivalence suites), pinned
	// directly: PositionsList (per-(securityId, portfolio) net view); the SetTargetPosition API; the
	// sub-objects' internal events firing before/consistently with the public surface; and PnLReceived2.

	private static readonly DateTime _newFeatureTradeTime = new(2024, 1, 1, 10, 0, 0, DateTimeKind.Utc);

	private static Order CreateNewFeatureOrder(Strategy owner, Security security, Portfolio portfolio, Sides side, decimal price, decimal volume, long txId)
		=> new()
		{
			TransactionId = txId,
			State = OrderStates.Pending,
			StrategyId = owner?.Id.To<string>(),
			Side = side,
			Price = price,
			Volume = volume,
			Security = security,
			Portfolio = portfolio,
			Time = new DateTime(2024, 1, 1, 10, 0, 0, DateTimeKind.Utc),
		};

	private static MyTrade CreateNewFeatureTrade(Order order, long tradeId, decimal price, decimal volume)
		=> new()
		{
			Order = order,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = tradeId,
				TradePrice = price,
				TradeVolume = volume,
				SecurityId = order.Security.ToSecurityId(),
				// LocalTime drives PnLReceived2's timestamp; set it (UTC) explicitly to pin that.
				ServerTime = _newFeatureTradeTime,
				LocalTime = _newFeatureTradeTime,
			},
		};

	// Drive a Pending->Active->fill cycle for an order with a strategy identifier.
	private static void RegisterFillThroughStrategy(Strategy strategy, Subscription sub,
		Security security, Portfolio portfolio, Sides side, decimal price, decimal volume, long txId, long tradeId)
	{
		var order = CreateNewFeatureOrder(strategy, security, portfolio, side, price, volume, txId);

		strategy.OnConnectorOrderReceived(sub, order);
		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		strategy.OnTradeReceived(sub, CreateNewFeatureTrade(order, tradeId, price, volume));
	}

	[TestMethod]
	public void PositionsList_KeyedBySecurityAndPortfolio_NetValuesPerKey()
	{
		var connMock = CreateMockConnector();

		var sec1 = CreateSecurity("AAA@NYSE");
		var sec2 = CreateSecurity("BBB@NYSE");
		var pf1 = CreatePortfolio("PF1");
		var pf2 = CreatePortfolio("PF2");

		// Primary (Security/Portfolio) is sec1/pf1 so the Position aggregate tracks that key.
		var strategy = new Strategy
		{
			Connector = connMock.Object,
			Security = sec1,
			Portfolio = pf1,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		// sec1/pf1: buy 10 then sell 4 -> net +6.
		RegisterFillThroughStrategy(strategy, sub, sec1, pf1, Sides.Buy, 100m, 10m, txId: 1, tradeId: 1);
		RegisterFillThroughStrategy(strategy, sub, sec1, pf1, Sides.Sell, 101m, 4m, txId: 2, tradeId: 2);

		// sec2/pf1: sell 5 -> net -5 (different security, same portfolio).
		RegisterFillThroughStrategy(strategy, sub, sec2, pf1, Sides.Sell, 50m, 5m, txId: 3, tradeId: 3);

		// sec1/pf2: buy 3 -> net +3 (same security, different portfolio -> distinct key, not folded into sec1/pf1).
		RegisterFillThroughStrategy(strategy, sub, sec1, pf2, Sides.Buy, 100m, 3m, txId: 4, tradeId: 4);

		var list = strategy.PositionsList;

		// Three distinct (securityId, portfolioName) keys.
		list.Count.AreEqual(3);

		var k1 = (sec1.ToSecurityId(), pf1.Name);
		var k2 = (sec2.ToSecurityId(), pf1.Name);
		var k3 = (sec1.ToSecurityId(), pf2.Name);

		IsTrue(list.ContainsKey(k1));
		IsTrue(list.ContainsKey(k2));
		IsTrue(list.ContainsKey(k3));

		list[k1].AreEqual(6m);   // +10 - 4
		list[k2].AreEqual(-5m);  // -5
		list[k3].AreEqual(3m);   // +3

		// The dictionary is keyed by securityId AND portfolio: sec1 under two portfolios stays split.
		AreNotEqual(k1, k3);

		// The Position aggregate (primary security/portfolio = sec1/pf1) stays consistent with the
		// matching dictionary entry and is NOT polluted by the other keys.
		strategy.Position.AreEqual(6m);
		strategy.Position.AreEqual(list[k1]);

		// Cross-check against the per-(security,portfolio) accessor that backs the aggregate.
		strategy.GetPositionValue(sec1, pf1).AreEqual(6m);
		strategy.GetPositionValue(sec2, pf1).AreEqual(-5m);
		strategy.GetPositionValue(sec1, pf2).AreEqual(3m);
	}

	// Drive the strategy to IsOnline=true: mark every tracked subscription Online, start, then raise
	// SubscriptionOnline so RefreshOnlineState (which needs ALL non-history-only subs Online) passes.
	private static async Task DriveOnlineAsync(Strategy strategy, Mock<IConnector> connMock, CancellationToken cancellationToken)
	{
		await MarkStartedAsync(strategy, cancellationToken);

		Subscription last = null;
		foreach (var s in strategy.Subscriptions.Subscriptions)
		{
			s.State = SubscriptionStates.Online;
			last = s;
		}

		connMock.Raise(c => c.SubscriptionOnline += null, last);
		IsTrue(strategy.IsOnline, "Strategy must be online so the target-position canTrade gate passes");
	}

	[TestMethod]
	public async Task SetTargetPosition_EmitsOrderTowardTarget_AndCancelClears()
	{
		var connMock = CreateMockConnector();
		var registered = new List<Order>();
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>())).Callback<Order>(registered.Add);

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new Strategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		// A non-history-only subscription that, once Online, makes the strategy Online.
		var sub = new Subscription(DataType.MarketDepth, security);
		strategy.Subscriptions.Subscribe(sub);
		await DriveOnlineAsync(strategy, connMock, CancellationToken);

		// No target set yet.
		IsNull(strategy.GetTargetPosition());

		// Current position is 0; target +7 must emit a Buy market order for the full delta toward target.
		strategy.SetTargetPosition(7m);

		strategy.GetTargetPosition().AreEqual(7m);

		AreEqual(1, registered.Count, "SetTargetPosition must emit one order toward the target");
		var order = registered[0];
		order.Side.AreEqual(Sides.Buy);
		order.Volume.AreEqual(7m);            // delta = target(7) - current(0)
		order.Type.AreEqual(OrderTypes.Market);
		order.Security.AreEqual(security);
		order.Portfolio.AreEqual(portfolio);

		// The target manager is the engaged object behind the high-level API.
		IsTrue(strategy.TargetPositionManager.GetTarget(security, portfolio) == 7m);

		// Cancelling the target clears it (GetTargetPosition -> null) and does not emit a new order.
		strategy.CancelTargetPosition();
		IsNull(strategy.GetTargetPosition());
		AreEqual(1, registered.Count, "CancelTargetPosition must not emit a new order");
	}

	/// <summary>
	/// A subscription that fails after it got going takes the data the strategy relies on with it: the strategy is no longer
	/// online, so it trades nothing on what that data last said. Only a subscription refused before it got going is left out.
	/// </summary>
	[TestMethod]
	public async Task ASubscriptionThatFailsAfterItWentOnlineTakesTheStrategyOffline()
	{
		var connMock = CreateMockConnector();
		var security = CreateSecurity();

		var strategy = new Strategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = CreatePortfolio(),
		};

		var sub = new Subscription(DataType.MarketDepth, security);
		strategy.Subscriptions.Subscribe(sub);

		connMock.Raise(c => c.SubscriptionStarted += null, sub);
		await DriveOnlineAsync(strategy, connMock, CancellationToken);

		sub.State = SubscriptionStates.Error;
		connMock.Raise(c => c.SubscriptionFailed += null, sub, new InvalidOperationException("The feed was lost."), true);

		IsFalse(strategy.IsOnline, "A strategy whose market data failed in the middle of its run is still online.");
	}

	[TestMethod]
	public async Task SetTargetPosition_WhenNotOnline_DoesNotEmitButRemembersTarget()
	{
		// Not online: the target is recorded but no order is emitted (target stored independently of execution).
		var connMock = CreateMockConnector();
		var registered = new List<Order>();
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>())).Callback<Order>(registered.Add);

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new Strategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		await MarkStartedAsync(strategy, CancellationToken);
		IsFalse(strategy.IsOnline);

		strategy.SetTargetPosition(5m);

		strategy.GetTargetPosition().AreEqual(5m);
		AreEqual(0, registered.Count, "No order may be emitted while canTrade (online) is false");

		// Cancelling still clears the remembered target.
		strategy.CancelTargetPosition();
		IsNull(strategy.GetTargetPosition());
	}

	[TestMethod]
	public async Task Engine_StateChanged_DrivesAndIsConsistentWith_PublicProcessStateChanged()
	{
		var connMock = CreateMockConnector();
		var strategy = new Strategy { Connector = connMock.Object };

		var engineStates = new List<ProcessStates>();
		var publicStates = new List<ProcessStates>();

		// Engine.StateChanged is the source that drives the public ProcessStateChanged (wired in the ctor):
		// both must observe the same state sequence.
		strategy.Engine.StateChanged += s => engineStates.Add(s);
		strategy.ProcessStateChanged += s => publicStates.Add(s.ProcessState);

		await MarkStartedAsync(strategy, CancellationToken);
		strategy.ProcessState.AreEqual(ProcessStates.Started);

		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopping), CancellationToken);
		strategy.ProcessState.AreEqual(ProcessStates.Stopping);

		// Each transition produced exactly one engine event and one public event, in the same order with
		// the same state values (the public surface mirrors the engine sub-object 1:1).
		engineStates.SequenceEqual([ProcessStates.Started, ProcessStates.Stopping]).AssertTrue();
		publicStates.SequenceEqual([ProcessStates.Started, ProcessStates.Stopping]).AssertTrue();
		engineStates.SequenceEqual(publicStates).AssertTrue();

		// The engine's own ProcessState is the authoritative value the public ProcessState reflects.
		strategy.Engine.ProcessState.AreEqual(strategy.ProcessState);
	}

	[TestMethod]
	public void OrderProcessor_Registered_FiresBeforeAndConsistentWith_PublicOrderReceived()
	{
		var connMock = CreateMockConnector();
		var strategy = new Strategy { Connector = connMock.Object };

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var sequence = new List<string>();
		Order registeredOrder = null;
		Order receivedOrder = null;

		strategy.OrderProcessor.Registered += o => { registeredOrder = o; sequence.Add("registered"); };
		strategy.OrderReceived += (_, o) => { receivedOrder = o; sequence.Add("received"); };

		// Pending snapshot: only OrderReceived fires (not yet Registered).
		var order = CreateNewFeatureOrder(strategy, security, portfolio, Sides.Buy, 100m, 10m, txId: 1);
		strategy.OnConnectorOrderReceived(sub, order);

		sequence.SequenceEqual(["received"]).AssertTrue();
		IsNull(registeredOrder);

		// Active transition: OrderProcessor.Registered fires, THEN the public OrderReceived for the same update.
		sequence.Clear();
		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		sequence.SequenceEqual(["registered", "received"]).AssertTrue();
		IsNotNull(registeredOrder);
		IsNotNull(receivedOrder);
		// Both events observed the SAME order instance.
		AreEqual(order, registeredOrder);
		AreEqual(order, receivedOrder);
		registeredOrder.TransactionId.AreEqual(1L);
		registeredOrder.State.AreEqual(OrderStates.Active);
	}

	[TestMethod]
	public void Trades_TradeAdded_FiresBeforeAndConsistentWith_PublicOwnTradeReceived()
	{
		var connMock = CreateMockConnector();
		var strategy = new Strategy { Connector = connMock.Object };

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var sequence = new List<string>();
		MyTrade addedTrade = null;
		MyTrade publicTrade = null;

		strategy.Trades.TradeAdded += t => { addedTrade = t; sequence.Add("added"); };
		strategy.OwnTradeReceived += (_, t) => { publicTrade = t; sequence.Add("public"); };

		var order = CreateNewFeatureOrder(strategy, security, portfolio, Sides.Buy, 100m, 10m, txId: 1);
		strategy.OnConnectorOrderReceived(sub, order);
		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		var trade = CreateNewFeatureTrade(order, tradeId: 7, price: 100m, volume: 10m);
		strategy.OnTradeReceived(sub, trade);

		// Sub-object TradeAdded precedes the public OwnTradeReceived, both once, same instance.
		sequence.SequenceEqual(["added", "public"]).AssertTrue();
		IsNotNull(addedTrade);
		IsNotNull(publicTrade);
		AreEqual(trade, addedTrade);
		AreEqual(trade, publicTrade);

		// The trade is now part of the public trade surface, consistent with the sub-object.
		strategy.Trades.MyTrades.Contains(trade).AssertTrue();
		strategy.MyTrades.Contains(trade).AssertTrue();
		strategy.Trades.MyTrades.Count().AreEqual(strategy.MyTrades.Count());
	}

	[TestMethod]
	public void Engine_UnrealizedPnLInterval_BackedBy_StrategyProperty()
	{
		// Strategy.UnrealizedPnLInterval delegates to the engine sub-object; pin that they stay in lock-step.
		var strategy = new Strategy();

		// Default 1 minute on both.
		strategy.UnrealizedPnLInterval.AreEqual(TimeSpan.FromMinutes(1));
		strategy.Engine.UnrealizedPnLInterval.AreEqual(TimeSpan.FromMinutes(1));

		strategy.UnrealizedPnLInterval = TimeSpan.FromSeconds(30);
		strategy.Engine.UnrealizedPnLInterval.AreEqual(TimeSpan.FromSeconds(30));
		strategy.UnrealizedPnLInterval.AreEqual(TimeSpan.FromSeconds(30));
	}

	[TestMethod]
	public void PnLReceived2_FiresWithPnLReceived_CarryingConsistentPayload()
	{
		var connMock = CreateMockConnector();

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new Strategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var sequence = new List<string>();
		var pnl2Count = 0;

		Portfolio capturedPf = null;
		DateTime capturedTime = default;
		decimal capturedRealized = 0;
		decimal? capturedUnrealized = null;
		decimal? capturedCommission = null;

#pragma warning disable CS0618 // PnLReceived is obsolete but still raised alongside PnLReceived2.
		strategy.PnLReceived += _ => sequence.Add("obsolete");
#pragma warning restore CS0618
		strategy.PnLReceived2 += (s, pf, time, realized, unrealized, commission) =>
		{
			sequence.Add("pnl2");
			pnl2Count++;
			capturedPf = pf;
			capturedTime = time;
			capturedRealized = realized;
			capturedUnrealized = unrealized;
			capturedCommission = commission;
		};

		// Opening buy at 100 (PnL == 0 -> no PnL change -> PnLReceived* must NOT fire yet).
		RegisterFillThroughStrategy(strategy, sub, security, portfolio, Sides.Buy, 100m, 10m, txId: 1, tradeId: 1);
		AreEqual(0, pnl2Count, "Opening trade with zero realized PnL must not raise PnLReceived2");

		// Closing sell at 110 realizes +100 of PnL -> PnL changes -> both events fire together.
		RegisterFillThroughStrategy(strategy, sub, security, portfolio, Sides.Sell, 110m, 10m, txId: 2, tradeId: 2);

		IsTrue(pnl2Count >= 1, "PnLReceived2 must fire when PnL recomputes on a realizing trade");

		// Both events fire together (same count) and PnLReceived2 carries the consistent detailed payload.
		var obsoleteCount = sequence.Count(x => x == "obsolete");
		var pnl2Seq = sequence.Count(x => x == "pnl2");
		obsoleteCount.AreEqual(pnl2Seq);
		AreEqual(strategy.PnLManager.RealizedPnL, capturedRealized,
			"PnLReceived2 realized must equal the live PnLManager.RealizedPnL");
		capturedRealized.AreEqual(100m);
		AreEqual(strategy.PnLManager.UnrealizedPnL, capturedUnrealized);
		AreEqual(strategy.Commission, capturedCommission);
		AreEqual(portfolio, capturedPf);
		// Time stamp is the realizing trade's LocalTime (UTC), not default.
		capturedTime.AreEqual(_newFeatureTradeTime);
		capturedTime.Kind.AreEqual(DateTimeKind.Utc);
	}

	#endregion

	#region Position seam: the order route and the trade route feeding the same order

	// Orders arrive as cumulative snapshots and both routes hand the same Order to the position
	// manager, so the same execution can reach it more than once. Applying it again must not move
	// the strategy's position.

	[TestMethod]
	public void PositionSeam_TradeFillThenDoneOrderSnapshot_CountsFillOnce()
	{
		// A full fill delivered as a trade, then the same order redelivered on the order route already
		// Done with zero balance: the strategy owns the fill once.

		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new Strategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var order = CreateNewFeatureOrder(strategy, security, portfolio, Sides.Buy, 100m, 10m, txId: 1);
		order.Balance = order.Volume;

		strategy.OnConnectorOrderReceived(sub, order);

		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		strategy.OnTradeReceived(sub, CreateNewFeatureTrade(order, tradeId: 1, price: 100m, volume: 10m));

		strategy.Position.AreEqual(10m);
		order.State.AreEqual(OrderStates.Done);
		order.Balance.AreEqual(0m);

		strategy.OnConnectorOrderReceived(sub, order);

		AreEqual(10m, strategy.Position, "The finished order snapshot repeats a fill that is already owned");
	}

	[TestMethod]
	public void PositionSeam_DoneOrderSnapshotDeliveredTwice_CountsFillOnce()
	{
		// Two transaction subscriptions deliver the same finished order: the fill counts once.

		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new Strategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub1 = new Subscription(DataType.Transactions);
		var sub2 = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub1);
		strategy.Subscriptions.Subscribe(sub2);

		var order = CreateNewFeatureOrder(strategy, security, portfolio, Sides.Buy, 100m, 10m, txId: 1);
		order.Balance = order.Volume;

		strategy.OnConnectorOrderReceived(sub1, order);

		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub1, order);

		order.State = OrderStates.Done;
		order.Balance = 0m;

		strategy.OnConnectorOrderReceived(sub1, order);
		strategy.Position.AreEqual(10m);

		strategy.OnConnectorOrderReceived(sub2, order);

		AreEqual(10m, strategy.Position, "The second subscription carries the same fill, not another one");
	}

	[TestMethod]
	public void PositionSeam_PartialTradeThenOrderSnapshotThenRest_CountsEachFillOnce()
	{
		// A partial fill through the trade route, then the matching order snapshot on the order route,
		// then the rest of the fill: the position follows the executed volume, never doubles it.

		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new Strategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var order = CreateNewFeatureOrder(strategy, security, portfolio, Sides.Buy, 100m, 10m, txId: 1);
		order.Balance = order.Volume;

		strategy.OnConnectorOrderReceived(sub, order);

		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		strategy.OnTradeReceived(sub, CreateNewFeatureTrade(order, tradeId: 1, price: 100m, volume: 4m));
		strategy.Position.AreEqual(4m);

		// The connector delivers the partially filled order the trade already applied.
		strategy.OnConnectorOrderReceived(sub, order);
		AreEqual(4m, strategy.Position, "The order snapshot repeats the partial fill already owned");

		strategy.OnTradeReceived(sub, CreateNewFeatureTrade(order, tradeId: 2, price: 100m, volume: 6m));
		strategy.Position.AreEqual(10m);

		strategy.OnConnectorOrderReceived(sub, order);
		AreEqual(10m, strategy.Position, "The finished order snapshot adds nothing beyond the two fills");
	}

	[TestMethod]
	public void PositionSeam_DoneOrderSnapshotThenTrade_CountsFillOnce()
	{
		// The routes in the other order: the finished order snapshot arrives first and the trade for the
		// same execution follows it.

		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new Strategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var order = CreateNewFeatureOrder(strategy, security, portfolio, Sides.Buy, 100m, 10m, txId: 1);
		order.Balance = order.Volume;

		strategy.OnConnectorOrderReceived(sub, order);

		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		order.State = OrderStates.Done;
		order.Balance = 0m;

		strategy.OnConnectorOrderReceived(sub, order);
		strategy.Position.AreEqual(10m);

		strategy.OnTradeReceived(sub, CreateNewFeatureTrade(order, tradeId: 1, price: 100m, volume: 10m));

		AreEqual(10m, strategy.Position, "The trade reports the execution the order snapshot already carried");
	}

	[TestMethod]
	public async Task PositionSeam_OrdinaryOrderAndTradeTraffic_KeepsErrorStateInfo()
	{
		// Ordinary traffic - a Pending snapshot, a fill, a repeated finished snapshot - says nothing is
		// wrong, so the strategy must still report itself healthy.

		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new Strategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		await MarkStartedAsync(strategy, CancellationToken);
		AreEqual(LogLevels.Info, strategy.ErrorState, "A started strategy reports Info before any traffic");

		var order = CreateNewFeatureOrder(strategy, security, portfolio, Sides.Buy, 100m, 10m, txId: 1);
		order.Balance = order.Volume;

		strategy.OnConnectorOrderReceived(sub, order);

		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);

		strategy.OnTradeReceived(sub, CreateNewFeatureTrade(order, tradeId: 1, price: 100m, volume: 10m));

		strategy.OnConnectorOrderReceived(sub, order);

		AreEqual(LogLevels.Info, strategy.ErrorState, "Nothing in this traffic is an error");
	}

	#endregion

	#region Statistics clock

	// Says what the PnL is at each step, so a test about when a report is made does not depend on how
	// the value in it is computed. A non-zero TradePnL is what makes the trade pipeline report at all.
	private sealed class ScriptedPnLManager : IPnLManager
	{
		public decimal RealizedPnL { get; set; }

		public decimal UnrealizedPnL { get; set; }

		public decimal TradePnL { get; set; }

		public void Reset()
		{
			RealizedPnL = default;
			UnrealizedPnL = default;
		}

		public void UpdateSecurity(Level1ChangeMessage l1Msg) { }

		public PnLInfo ProcessMessage(Message message, ICollection<PortfolioPnLManager> changedPortfolios = null)
			=> message is ExecutionMessage { TradeId: not null } execMsg && execMsg.DataType == DataType.Transactions
				? new PnLInfo(execMsg.ServerTime, 0m, TradePnL)
				: null;

		public ValueTask<IPnLManager> CloneAsync(CancellationToken cancellationToken)
			=> new(new ScriptedPnLManager { RealizedPnL = RealizedPnL, UnrealizedPnL = UnrealizedPnL, TradePnL = TradePnL });

		public Task LoadAsync(SettingsStorage storage, CancellationToken cancellationToken)
			=> Task.CompletedTask;

		public Task SaveAsync(SettingsStorage storage, CancellationToken cancellationToken)
			=> Task.CompletedTask;
	}

	// Keeps, next to every reported PnL, the market time in force when the strategy reported it, so a
	// test can measure the same observations on the times the market gave them.
	private sealed class ClockRecordingStatisticManager(IStatisticManager inner, Func<DateTime> marketTime) : IStatisticManager
	{
		private readonly IStatisticManager _inner = inner ?? throw new ArgumentNullException(nameof(inner));
		private readonly Func<DateTime> _marketTime = marketTime ?? throw new ArgumentNullException(nameof(marketTime));

		public List<(DateTime Stamped, DateTime Market, decimal PnL, decimal? Commission)> PnLReports { get; } = [];

		public IStatisticParameter[] Parameters => _inner.Parameters;

		public void AddPnL(DateTime time, decimal pnl, decimal? commission)
		{
			PnLReports.Add((time, _marketTime(), pnl, commission));
			_inner.AddPnL(time, pnl, commission);
		}

		public void AddPosition(DateTime time, decimal position) => _inner.AddPosition(time, position);

		public void AddMyTrade(PnLInfo info) => _inner.AddMyTrade(info);

		public void AddNewOrder(Order order) => _inner.AddNewOrder(order);

		public void AddChangedOrder(Order order) => _inner.AddChangedOrder(order);

		public void AddRegisterFailedOrder(OrderFail fail) => _inner.AddRegisterFailedOrder(fail);

		public void AddFailedOrderCancel(OrderFail fail) => _inner.AddFailedOrderCancel(fail);

		public void Reset() => _inner.Reset();

		public async Task LoadAsync(SettingsStorage storage, CancellationToken cancellationToken)
		{
			await _inner.LoadAsync(storage, cancellationToken);
		}

		public async Task SaveAsync(SettingsStorage storage, CancellationToken cancellationToken)
		{
			await _inner.SaveAsync(storage, cancellationToken);
		}

		public void Dispose() => _inner.Dispose();
	}

	private const decimal _statsBeginValue = 100000m;

	private static readonly DateTime _statsStart = new(2024, 1, 3, 15, 0, 0, DateTimeKind.Utc);

	private static ExecutionMessage CreateStatsTick(Security security, DateTime time, decimal price)
		=> new()
		{
			DataTypeEx = DataType.Ticks,
			SecurityId = security.ToSecurityId(),
			TradeId = time.Ticks,
			TradePrice = price,
			TradeVolume = 1m,
			ServerTime = time,
			LocalTime = time,
		};

	private static MyTrade CreateStatsFill(Security security, Portfolio portfolio, long tradeId, DateTime time)
	{
		var order = new Order
		{
			TransactionId = tradeId * 100,
			State = OrderStates.Active,
			Side = Sides.Sell,
			Price = 100m,
			Volume = 1m,
			Balance = 1m,
			Security = security,
			Portfolio = portfolio,
			Time = time,
			LocalTime = time,
		};

		return new MyTrade
		{
			Order = order,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = tradeId,
				TradePrice = 100m,
				TradeVolume = 1m,
				SecurityId = security.ToSecurityId(),
				ServerTime = time,
				LocalTime = time,
			},
		};
	}

	// Drives the two places a strategy reports its PnL from - a position re-mark and a realizing fill -
	// over a week of market time, with the engine's unrealized-PnL refresh happening only on the very
	// first message. The market time is the mock connector's clock, so the strategy has one available.
	private async Task<ClockRecordingStatisticManager> ReportOnBothPathsAsync()
	{
		var marketTime = _statsStart;

		var connMock = CreateMockConnector();
		connMock.As<ITimeProvider>().SetupGet(p => p.CurrentTime).Returns(() => marketTime);

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var pnl = new ScriptedPnLManager();

		using var strategy = new StatsSwapStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
			PnLManager = pnl,
			UnrealizedPnLInterval = TimeSpan.FromDays(30),
		};

		var recorder = new ClockRecordingStatisticManager(new StatisticManager(), () => marketTime);
		strategy.UseStatisticManager(recorder);

		var sharpe = recorder.Parameters.OfType<SharpeRatioParameter>().First();
		sharpe.BeginValue = _statsBeginValue;
		sharpe.RiskFreeRate = 0m;

		strategy.SetPositionValue(security, portfolio, 10m, _statsStart);

		// Day offset, the strategy's total PnL at that moment, and which of the two paths reports it.
		(double Day, decimal PnL, bool IsFill)[] steps =
		[
			(0.0, 0m, false),
			(0.5, 10000m, false),
			(1.5, 20000m, true),
			(2.5, 30000m, false),
			(3.5, 25000m, false),
			(4.5, 40000m, true),
			(5.5, 38000m, false),
			(6.5, 50000m, false),
		];

		var tradeId = 0L;

		foreach (var (day, value, isFill) in steps)
		{
			marketTime = _statsStart.AddDays(day);

			if (isFill)
			{
				pnl.TradePnL = value - (pnl.RealizedPnL + pnl.UnrealizedPnL);
				pnl.RealizedPnL = value;
				pnl.UnrealizedPnL = 0m;

				strategy.Trades.TryAdd(CreateStatsFill(security, portfolio, ++tradeId, marketTime))
					.AssertTrue("the fill has to be taken for its PnL to be reported");
			}
			else
			{
				pnl.UnrealizedPnL = value - pnl.RealizedPnL;

				await strategy.OnNewMessage(CreateStatsTick(security, marketTime, 100m + (decimal)day), CancellationToken);
			}
		}

		(recorder.PnLReports.Count > 0).AssertTrue("the strategy has to report something for the comparison to be about");

		return recorder;
	}

	/// <summary>
	/// A strategy reports its PnL from a position re-mark and from a realizing fill, and the
	/// risk-adjusted ratios lay their period grid on the times those reports carry. Both paths report
	/// the same equity curve, so both have to name the same moment - the strategy's own clock. A path
	/// stamping from a clock of its own puts a report in a neighbouring period, and the ratio is then
	/// measured on boundaries that never happened.
	/// </summary>
	[TestMethod]
	public async Task Statistics_BothReportingPaths_MeasureTheRatioOnTheStrategyClock()
	{
		var recorder = await ReportOnBothPathsAsync();

		var measured = recorder.Parameters.OfType<SharpeRatioParameter>().First();

		var implied = new SharpeRatioParameter { BeginValue = _statsBeginValue, RiskFreeRate = 0m };

		foreach (var report in recorder.PnLReports)
			implied.Add(report.Market, report.PnL, report.Commission);

		(implied.Value != 0).AssertTrue("the market times have to imply a ratio for the comparison to be about");

		measured.Value.AssertEqual(implied.Value,
			$"the strategy measured {measured.Value} where its own market times imply {implied.Value}");
	}

	/// <summary>
	/// The grid a risk-adjusted ratio lays on the reports only holds while the reports advance: a report
	/// stamped behind one already made closes no boundary, and it replaces the level the open period is
	/// holding, so the boundary that does close, closes on a level from the wrong side of it.
	/// </summary>
	[TestMethod]
	public async Task Statistics_Reports_NeverGoBackInTime()
	{
		var recorder = await ReportOnBothPathsAsync();

		var stamps = recorder.PnLReports;

		for (var i = 1; i < stamps.Count; i++)
		{
			(stamps[i].Stamped >= stamps[i - 1].Stamped).AssertTrue(
				$"report {i} of {stamps[i].PnL} at {stamps[i].Market} was stamped {stamps[i].Stamped}, behind the {stamps[i - 1].Stamped} of the report before it");
		}
	}

	#endregion
}
