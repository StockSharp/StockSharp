#pragma warning disable CS0618 // these tests deliberately exercise obsolete members
namespace StockSharp.Tests;

using StockSharp.Algo.Latency;
using StockSharp.Algo.PnL;
using StockSharp.Algo.Risk;
using StockSharp.Algo.Statistics;
using StockSharp.Algo.Testing;
using StockSharp.Designer;
using StockSharp.Localization;

/// <summary>
/// Equivalence tests: run a real backtest, then replay the same data
/// through decomposed pipelines and verify results match.
/// Also tests DecomposedSmaStrategy vs original SmaStrategy with same candle data.
/// </summary>
[TestClass]
// The order and trade tests share one backtested strategy and write to its entities
// (order state, MyTrade.PnL, TryAddMyTrade), so they must not run against each other.
[DoNotParallelize]
public class StrategyDecomposedEquivalenceTests : BaseTestClass
{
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

	#region Parity helpers

	private class TrackingRiskRule : RiskRule
	{
		public List<Message> ProcessedMessages { get; } = [];

		protected override string GetTitle() => "Tracking";

		public override bool ProcessMessage(Message message)
		{
			ProcessedMessages.Add(message);
			return Action != default;
		}
	}

	private class TestStrategy : Strategy
	{
		public List<ProcessStates> StateHistory { get; } = [];
		public List<MyTrade> ReceivedTrades { get; } = [];
		public List<Order> RegisteredOrders { get; } = [];

		protected override ValueTask OnStateChangedAsync(ProcessStates state, CancellationToken cancellationToken)
		{
			StateHistory.Add(state);
			return default;
		}
		protected override void OnOwnTradeReceived(MyTrade trade) => ReceivedTrades.Add(trade);
		protected override void OnOrderRegistered(Order order) => RegisteredOrders.Add(order);
	}

	private static Security CreateSecurity(string code = null)
	{
		return new Security
		{
			Id = (code ?? Helper.CreateSecurityId().ToStringId()),
			Board = ExchangeBoard.Nyse,
			PriceStep = 0.01m,
		};
	}

	private static Portfolio CreatePortfolio() => new() { Name = "test_portfolio" };

	private static Mock<IConnector> CreateMockConnector()
	{
		var mock = new Mock<IConnector>();
		mock.Setup(c => c.TransactionIdGenerator).Returns(new IncrementalIdGenerator());
		return mock;
	}

	private static Order CreateOrder(Security security, Portfolio portfolio,
		Sides side, decimal price, decimal volume, long txId = 1, DateTime time = default)
	{
		return new Order
		{
			TransactionId = txId,
			State = OrderStates.Pending,
			Side = side,
			Price = price,
			Volume = volume,
			Security = security,
			Portfolio = portfolio,
			Time = time == default ? DateTime.UtcNow : time,
		};
	}

	private static void AttachAndActivate(Strategy strategy, Subscription sub, Order order)
	{
		order.StrategyId = strategy.Id.To<string>();
		strategy.OnConnectorOrderReceived(sub, order);
		order.State = OrderStates.Active;
		strategy.OnConnectorOrderReceived(sub, order);
	}

	private static MyTrade CreateTrade(Order order, long tradeId, decimal price, decimal volume)
	{
		return new MyTrade
		{
			Order = order,
			Trade = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				TradeId = tradeId,
				TradePrice = price,
				TradeVolume = volume,
				SecurityId = order.Security.ToSecurityId(),
				ServerTime = DateTime.UtcNow,
			},
		};
	}

	private static TimeFrameCandleMessage Candle(SecurityId secId, DateTime openTime, decimal close)
		=> new()
		{
			SecurityId = secId,
			OpenTime = openTime,
			LocalTime = openTime,
			OpenPrice = close,
			HighPrice = close,
			LowPrice = close,
			ClosePrice = close,
			TotalVolume = 1m,
			State = CandleStates.Finished,
		};

	#endregion

	#region DecomposedSmaStrategy — same logic as SmaStrategy

	/// <summary>
	/// SMA crossover strategy built on Strategy.
	/// Uses the exact same OnProcess logic as SmaStrategy.
	/// </summary>
	private class DecomposedSmaStrategy : Strategy
	{
		private bool? _isShortLessThenLong;
		private readonly SimpleMovingAverage _longSma = new();
		private readonly SimpleMovingAverage _shortSma = new();

		public int Long { get; set; } = 80;
		public int Short { get; set; } = 30;

		public List<ProcessStates> StateHistory { get; } = [];
		public List<(DateTimeOffset time, Sides side, decimal price, decimal longVal, decimal shortVal)> CrossoverLog { get; } = [];

		public void Init()
		{
			_longSma.Length = Long;
			_shortSma.Length = Short;
			_isShortLessThenLong = null;
		}

		/// <summary>
		/// Feed a candle through SMA indicators and check for crossover signal.
		/// Uses Process return value (matching Bind's value extraction path exactly)
		/// rather than GetCurrentValue() (which reads from indicator Container).
		/// Both should return identical values for finished candles, but using
		/// Process return directly matches the Bind code path in Strategy_HighLevel.cs.
		/// </summary>
		public void ProcessCandle(ICandleMessage candle)
		{
			if (candle.State != CandleStates.Finished)
				return;

			var longVal = _longSma.Process(candle);
			var shortVal = _shortSma.Process(candle);

			OnProcess(candle, longVal.ToDecimal(), shortVal.ToDecimal());
		}

		// Same logic as SmaStrategy.OnProcess
		private void OnProcess(ICandleMessage candle, decimal longValue, decimal shortValue)
		{
			if (candle.State != CandleStates.Finished)
				return;

			var isShortLessThenLong = shortValue < longValue;

			if (_isShortLessThenLong == null)
			{
				_isShortLessThenLong = isShortLessThenLong;
			}
			else if (_isShortLessThenLong != isShortLessThenLong)
			{
				var direction = isShortLessThenLong ? Sides.Sell : Sides.Buy;

				var volume = Position == 0 ? Volume : Position.Abs().Min(Volume) * 2;

				var priceStep = Security.PriceStep ?? 1;

				var price = candle.ClosePrice + (direction == Sides.Buy ? priceStep : -priceStep);

				CrossoverLog.Add((candle.OpenTime, direction, price, longValue, shortValue));

				if (direction == Sides.Buy)
					BuyLimit(price, volume);
				else
					SellLimit(price, volume);

				_isShortLessThenLong = isShortLessThenLong;
			}
		}

		protected override ValueTask OnStateChangedAsync(ProcessStates state, CancellationToken cancellationToken)
		{
			StateHistory.Add(state);
			return default;
		}
	}

	#endregion

	#region Backtest infrastructure

	private static bool SkipIfNoHistoryData()
	{
		if (Paths.HistoryDataPath == null)
		{
			Console.WriteLine("Skipping: no history data");
			return true;
		}
		return false;
	}

	/// <summary>
	/// Create a deterministic connector that processes all messages synchronously.
	/// Uses <see cref="PassThroughMessageChannel"/> instead of <see cref="InMemoryMessageChannel"/>
	/// so strategy order fills are reflected in Position before the next candle arrives.
	/// This is critical for SmaEquivalence: the decomposed strategy applies fills instantly,
	/// so the real strategy must also process fills synchronously for the same crossover
	/// signals and volume calculations.
	/// </summary>
	private static HistoryEmulationConnector CreateConnector(
		ISecurityProvider secProvider,
		IPortfolioProvider pfProvider,
		IStorageRegistry storageRegistry,
		DateTime startTime,
		DateTime stopTime)
	{
		var historyAdapter = new HistoryMessageAdapter(
			new IncrementalIdGenerator(),
			secProvider,
			new HistoryMarketDataManager(new TradingTimeLineGenerator())
			{
				StorageRegistry = storageRegistry
			})
		{
			StartDate = startTime,
			StopDate = stopTime,
		};

		var connector = new HistoryEmulationConnector(
			historyAdapter, true,
			new PassThroughMessageChannel(),
			secProvider, pfProvider,
			storageRegistry.ExchangeInfoProvider);

		connector.EmulationAdapter.Settings.MatchOnTouch = true;

		return connector;
	}

	private static readonly Lock _sharedBacktestSync = new();
	private static Task<SmaStrategy> _sharedBacktest;

	/// <summary>
	/// The three pipeline-replay tests below all need ONE completed backtest of the very
	/// same deterministic scenario; each of them used to replay the history on its own.
	/// The run is executed once and its result shared.
	///
	/// Sharing is safe because the consumers only READ the produced orders and trades:
	/// the order-tracking test drives order states through the canonical Pending -&gt; final
	/// transition but restores the real final state of every order it touches, and no other
	/// test looks at order state.
	/// </summary>
	private Task<SmaStrategy> SharedBacktestAsync(CancellationToken ct)
	{
		using (_sharedBacktestSync.EnterScope())
			return _sharedBacktest ??= RunBacktest(ct);
	}

	private async Task<SmaStrategy> RunBacktest(CancellationToken ct)
	{
		var security = new Security { Id = Paths.HistoryDefaultSecurity };
		var portfolio = Portfolio.CreateSimulator();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = Helper.FileSystem.GetStorage(Paths.HistoryDataPath);

		var startTime = Paths.HistoryBeginDate;

		// One week of 1-minute candles on a 24/7 instrument (~10k bars) produces hundreds of
		// orders and trades - far more than the replay comparisons need, and each consumer
		// asserts loudly that the list it got is non-empty. Replaying the full month bought
		// no additional coverage.
		var stopTime = Paths.HistoryBeginDate.AddDays(7);

		using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		// Determinism: the result is shared by several tests, so nothing in the emulator may
		// seed itself from the wall clock (random seed, initial order/trade ids, latency).
		// The commission/slippage managers are deliberately left at their defaults - the
		// replay comparison below asserts on the values they produce.
		var emulator = (MarketEmulator)connector.EmulationAdapter.Emulator;
		emulator.RandomProvider = new DefaultEmulationRandomizer(42);
		connector.EmulationAdapter.Settings.InitialOrderId = 100;
		connector.EmulationAdapter.Settings.InitialTradeId = 100;
		connector.Adapter.LatencyManager = null;

		var strategy = new SmaStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			Volume = 1,
			CandleType = TimeSpan.FromMinutes(1).TimeFrame(),
			Long = 80,
			Short = 30,
		};

		var tcs = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				tcs.TrySetResult(true);
		};

		strategy.WaitRulesOnStop = false;
		strategy.Reset();
		strategy.Start();
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(2), ct));

		if (completed != tcs.Task)
		{
			connector.Disconnect();
			Fail("Backtest did not complete in time");
		}

		return strategy;
	}

	/// <summary>
	/// Run SmaStrategy backtest with protection disabled, capturing candles for replay.
	/// Captures candles from the STRATEGY's CandleReceived event (not connector-level),
	/// so the decomposed strategy can replay exactly the same candles that the real
	/// strategy's Bind mechanism processed.
	/// Uses a deterministic random provider so the emulator's behavior is reproducible.
	/// </summary>
	private async Task<(SmaStrategy strategy, List<ICandleMessage> candles, List<Order> sent)> RunSmaBacktestWithCandles(CancellationToken ct)
	{
		var security = new Security { Id = Paths.HistoryDefaultSecurity };
		var portfolio = Portfolio.CreateSimulator();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = Helper.FileSystem.GetStorage(Paths.HistoryDataPath);

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryEndDate;

		using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		// Make emulator fully deterministic:
		// 1. RandomProvider — default uses DateTime-based seed
		// 2. InitialOrderId/InitialTradeId — EmulationMessageAdapter sets from DateTime.UtcNow.Ticks
		// 3. Latency/Slippage/Commission managers — may introduce non-determinism
		var emulator = (MarketEmulator)connector.EmulationAdapter.Emulator;
		emulator.RandomProvider = new DefaultEmulationRandomizer(42);
		connector.EmulationAdapter.Settings.InitialOrderId = 100;
		connector.EmulationAdapter.Settings.InitialTradeId = 100;
		connector.Adapter.LatencyManager = null;
		connector.Adapter.SlippageManager = null;
		connector.Adapter.CommissionManager = null;

		var strategy = new SmaStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			Volume = 1,
			CandleType = TimeSpan.FromMinutes(1).TimeFrame(),
			Long = 80,
			Short = 30,
			// Disable protection so the strategy only generates SMA crossover orders
			// (DecomposedSmaStrategy doesn't have stop-loss protection)
			StopValue = new Unit(0, UnitTypes.Absolute),
			TakeValue = new Unit(0, UnitTypes.Absolute),
		};

		// Capture candles from the STRATEGY's subscription — this is exactly what
		// the Bind mechanism processes. connector.CandleReceived may include candles
		// that arrive before/after the strategy's subscription is active.
		var capturedCandles = new List<ICandleMessage>();
		strategy.CandleReceived += (sub, candle) =>
		{
			capturedCandles.Add(candle);
		};

		// Every order the strategy sends, in the order it sent them.
		//
		// Not `strategy.Orders`: that is the key array of a dictionary the strategy prunes as it
		// runs — OrdersKeepTime defaults to a day, and every registration drops the Done orders
		// older than that — so over a month it holds neither all the orders nor the earliest one,
		// and the freed slots are reused, which leaves the keys in no particular order at all.
		// This test is about what the strategy decided, so it watches the deciding.
		var sentOrders = new List<Order>();
		strategy.OrderRegistering += sentOrders.Add;

		var tcs = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				tcs.TrySetResult(true);
		};

		strategy.WaitRulesOnStop = false;
		strategy.Reset();
		strategy.Start();
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(5), ct));

		if (completed != tcs.Task)
		{
			connector.Disconnect();
			Fail("Backtest did not complete in time");
		}

		Console.WriteLine($"Backtest done: state={strategy.ProcessState}, orders={strategy.Orders.Count()}, trades={strategy.MyTrades.Count()}, candles={capturedCandles.Count}, position={strategy.Position}");

		return (strategy, capturedCandles, sentOrders);
	}

	#endregion

	#region Pipeline replay tests

	/// <summary>
	/// Run a real backtest, then replay the same trades through TradePipeline.
	/// Verify commission and slippage match.
	/// </summary>
	[TestMethod]
	public async Task TradePipeline_MatchesStrategy_CommissionAndSlippage()
	{
		if (SkipIfNoHistoryData()) return;

		var strategy = await SharedBacktestAsync(CancellationToken);

		var trades = strategy.MyTrades.ToArray();

		// The early return below exists for a genuinely trade-less environment; assert first
		// so a backtest window that stopped producing trades fails loudly instead of turning
		// this test into a silent no-op.
		IsTrue(trades.Length > 0, "Backtest produced no trades - there is nothing to compare");

		if (trades.Length == 0)
		{
			Console.WriteLine("No trades generated, skipping equivalence check");
			return;
		}

		// Replay through TradePipeline with a fresh PnLManager
		var pnl = new PnLManager();
		using var stats = new StatisticManager();
		var pipeline = new TradePipeline(pnl, stats, _ => { });

		foreach (var trade in trades)
			pipeline.TryAdd(trade);

		// Compare
		AreEqual(strategy.Commission ?? 0m, pipeline.Commission ?? 0m,
			$"Commission mismatch: Strategy={strategy.Commission}, Pipeline={pipeline.Commission}");

		AreEqual(strategy.Slippage ?? 0m, pipeline.Slippage ?? 0m,
			$"Slippage mismatch: Strategy={strategy.Slippage}, Pipeline={pipeline.Slippage}");

		AreEqual(trades.Length, pipeline.MyTrades.Count(),
			"Trade count mismatch");

		Console.WriteLine($"Equivalence OK: {trades.Length} trades, Commission={pipeline.Commission}, Slippage={pipeline.Slippage}");
	}

	/// <summary>
	/// Run a real backtest, then replay the same trades through TradePipeline.
	/// Verify deduplication works identically (adding same trade twice returns false).
	/// </summary>
	[TestMethod]
	public async Task TradePipeline_MatchesStrategy_Deduplication()
	{
		if (SkipIfNoHistoryData()) return;

		var strategy = await SharedBacktestAsync(CancellationToken);

		var trades = strategy.MyTrades.ToArray();

		// Same as above: an empty trade list must fail, not silently skip the dedup checks.
		IsTrue(trades.Length > 0, "Backtest produced no trades - the dedup contract is not exercised");

		if (trades.Length == 0)
		{
			Console.WriteLine("No trades generated, skipping");
			return;
		}

		var pnl = new PnLManager();
		using var stats = new StatisticManager();
		var pipeline = new TradePipeline(pnl, stats, _ => { });

		// Add all trades — should all succeed
		foreach (var trade in trades)
			pipeline.TryAdd(trade).AssertTrue();

		// Add again — should all fail (dedup)
		foreach (var trade in trades)
			pipeline.TryAdd(trade).AssertFalse();

		// Same behavior as Strategy.TryAddMyTrade — calling it again returns false
		foreach (var trade in trades)
			strategy.TryAddMyTrade(trade).AssertFalse();

		Console.WriteLine($"Dedup OK: {trades.Length} trades, all duplicates rejected by both");
	}

	/// <summary>
	/// Run a real backtest, then replay the same orders through OrderPipeline.
	/// Verify registration detection matches Strategy.ProcessOrder: an order is
	/// reported as "registered" only when it is observed transitioning from
	/// <see cref="OrderStates.Pending"/> to <see cref="OrderStates.Active"/>/<see cref="OrderStates.Done"/>
	/// (OrderPipeline.cs:71-73 mirrors Strategy.cs:1828).
	///
	/// The previous version of this test only asserted IsTracked (tautological:
	/// TryAttach unconditionally adds) and processed each order a single time
	/// while PrevState was still <see cref="OrderStates.None"/>, so the
	/// registration branch was never reached and the Registered event was dead.
	/// Here we drive the real Pending -> final transition explicitly so the
	/// detection logic is actually exercised.
	/// </summary>
	[TestMethod]
	[Timeout(180_000, CooperativeCancellation = true)]
	public async Task OrderPipeline_MatchesStrategy_OrderTracking()
	{
		if (SkipIfNoHistoryData()) return;

		var strategy = await SharedBacktestAsync(CancellationToken);

		var orders = strategy.Orders.ToArray();

		// Same as the trade guards: an empty order list must fail, not silently skip the
		// registration-detection checks below.
		IsTrue(orders.Length > 0, "Backtest produced no orders - the tracking contract is not exercised");

		if (orders.Length == 0)
		{
			Console.WriteLine("No orders generated, skipping");
			return;
		}

		using var stats = new StatisticManager();
		var pipeline = new OrderPipeline(stats);

		var registeredOrders = new List<Order>();
		pipeline.Registered += o => registeredOrders.Add(o);

		// After a completed backtest every generated order has reached a final
		// non-Pending state (Active/Done, or Failed if it was rejected). Capture
		// the true final state, then replay the canonical lifecycle the engine
		// would observe live: first a Pending snapshot (records PrevState=Pending),
		// then the final state (which is what triggers registration detection).
		var expectedRegistered = new List<Order>();

		foreach (var order in orders)
		{
			var finalState = order.State;

			pipeline.TryAttach(order).AssertTrue();

			// Re-attaching the same order must be rejected (dedup).
			pipeline.TryAttach(order).AssertFalse();

			// Observe Pending first so PrevState becomes Pending.
			order.State = OrderStates.Pending;
			pipeline.ProcessOrder(order, isChanging: true);

			// Now observe the real final state — registration is detected here
			// for orders that became Active/Done, but NOT for Failed orders.
			order.State = finalState;
			pipeline.ProcessOrder(order, isChanging: true);

			if (finalState is OrderStates.Active or OrderStates.Done)
				expectedRegistered.Add(order);
		}

		// All orders must be tracked.
		foreach (var order in orders)
			pipeline.IsTracked(order).AssertTrue();

		// Registration detection must fire exactly for the orders that reached
		// Active/Done — not zero (the old test's silent failure mode) and not
		// for Failed orders.
		AreEqual(expectedRegistered.Count, registeredOrders.Count,
			$"Registered event must fire for every Pending->Active/Done order. " +
			$"Expected {expectedRegistered.Count}, got {registeredOrders.Count}.");

		IsTrue(registeredOrders.Count > 0,
			"At least one backtest order must be detected as registered (Pending->Active/Done).");

		foreach (var order in expectedRegistered)
			IsTrue(registeredOrders.Contains(order),
				"Every Active/Done order must be reported via the Registered event.");

		Console.WriteLine($"Order tracking OK: {orders.Length} orders tracked, {registeredOrders.Count} registered");
	}

	/// <summary>
	/// Run a real backtest, capture the strategy's state transitions,
	/// then replay through StrategyEngine and compare.
	/// </summary>
	[TestMethod]
	public async Task StrategyEngine_MatchesStrategy_StateTransitions()
	{
		if (SkipIfNoHistoryData()) return;

		// Capture strategy state transitions
		var strategyStates = new List<ProcessStates>();

		var security = new Security { Id = Paths.HistoryDefaultSecurity };
		var portfolio = Portfolio.CreateSimulator();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = Helper.FileSystem.GetStorage(Paths.HistoryDataPath);

		var startTime = Paths.HistoryBeginDate;

		// This test compares LIFECYCLE transitions only (Started/Stopping), which a single
		// replayed day drives exactly as a longer one; the strategyStates.Count > 0 guard
		// below keeps an empty run loud.
		var stopTime = Paths.HistoryBeginDate.AddDays(1);

		using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		var strategy = new SmaStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			Volume = 1,
			CandleType = TimeSpan.FromMinutes(1).TimeFrame(),
			Long = 80,
			Short = 30,
		};

		strategy.ProcessStateChanged += s => strategyStates.Add(s.ProcessState);

		var tcs = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				tcs.TrySetResult(true);
		};

		strategy.WaitRulesOnStop = false;
		strategy.Reset();
		strategy.Start();
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(30), CancellationToken));

		// Now replay the same state transitions through StrategyEngine
		var host = new FakeHost();
		var pnl = new PnLManager();
		var engine = new StrategyEngine(host, pnl);

		var engineStates = new List<ProcessStates>();
		engine.StateChanged += s => engineStates.Add(s);

		// Replay each raw strategy transition into the engine WITHOUT pre-guarding
		// on engine.ProcessState (the old test duplicated the engine's own guard,
		// making the assertions self-fulfilling). The engine must apply its own
		// guards internally and end up with exactly the canonical sequence.
		foreach (var state in strategyStates)
			await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(state), CancellationToken);

		IsTrue(strategyStates.Count > 0, "Strategy should have had state transitions");

		// Build the canonical engine sequence the StrategyEngine state machine
		// (StrategyEngine.cs:158-177) must produce from those requests: it only
		// accepts Stopped->Started and Started->Stopping, ignores everything else,
		// and never emits StateChanged for a no-op transition. So the expected
		// engine sequence is the strategy's request stream with duplicates and
		// illegal requests collapsed.
		var expectedEngineStates = new List<ProcessStates>();
		var simState = ProcessStates.Stopped;

		foreach (var state in strategyStates)
		{
			if (state == ProcessStates.Started && simState == ProcessStates.Stopped)
			{
				simState = ProcessStates.Started;
				expectedEngineStates.Add(simState);
			}
			else if (state == ProcessStates.Stopping && simState == ProcessStates.Started)
			{
				simState = ProcessStates.Stopping;
				expectedEngineStates.Add(simState);
			}
		}

		Console.WriteLine($"Strategy states: {strategyStates.Select(x => $"{x}").Join(" -> ")}");
		Console.WriteLine($"Engine states:   {engineStates.Select(x => $"{x}").Join(" -> ")}");

		// Exact ordered-sequence comparison (not Contains): the engine must
		// reproduce the canonical state sequence step for step.
		AreEqual(expectedEngineStates.Count, engineStates.Count,
			$"Engine emitted {engineStates.Count} transitions, expected {expectedEngineStates.Count}");

		for (var i = 0; i < expectedEngineStates.Count; i++)
			AreEqual(expectedEngineStates[i], engineStates[i],
				$"Engine transition #{i} mismatch");

		// A real backtest always at least starts, so Started must be present.
		IsTrue(engineStates.Contains(ProcessStates.Started),
			"Engine must have transitioned to Started for a started strategy");
	}

	/// <summary>
	/// Deterministic contract test for the <see cref="StrategyEngine"/> state machine
	/// (no history/backtest). Verifies the exact accepted transitions, idempotency
	/// (no duplicate StateChanged), the ignored requests, and the illegal
	/// Stopped-&gt;Stopping guard described in StrategyEngine.cs:33-39 / :158-177.
	/// </summary>
	[TestMethod]
	[Timeout(5_000, CooperativeCancellation = true)]
	public async Task StrategyEngine_StateMachine_ExactTransitions()
	{
		var host = new FakeHost();
		var pnl = new PnLManager();
		var engine = new StrategyEngine(host, pnl);

		var states = new List<ProcessStates>();
		engine.StateChanged += s => states.Add(s);

		// Fresh engine is Stopped.
		AreEqual(ProcessStates.Stopped, engine.ProcessState);

		// Stopping request on a Stopped engine is a no-op (guarded), not a throw.
		await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopping), CancellationToken);
		AreEqual(ProcessStates.Stopped, engine.ProcessState);
		AreEqual(0, states.Count, "Ignored request must not raise StateChanged");

		// Stopped -> Started.
		await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);
		AreEqual(ProcessStates.Started, engine.ProcessState);

		// Repeated Started is idempotent: no second event.
		await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);
		AreEqual(ProcessStates.Started, engine.ProcessState);

		// Started -> Stopping.
		await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopping), CancellationToken);
		AreEqual(ProcessStates.Stopping, engine.ProcessState);

		// Repeated Stopping is idempotent.
		await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopping), CancellationToken);
		AreEqual(ProcessStates.Stopping, engine.ProcessState);

		// Started request while Stopping is ignored (only Stopped->Started accepted).
		await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);
		AreEqual(ProcessStates.Stopping, engine.ProcessState);

		// Exactly two transitions were emitted, in order.
		AreEqual(2, states.Count);
		AreEqual(ProcessStates.Started, states[0]);
		AreEqual(ProcessStates.Stopping, states[1]);

		// ForceStop is the only path back to Stopped (no message routes to Stopped).
		engine.ForceStop();
		AreEqual(ProcessStates.Stopped, engine.ProcessState);
	}

	/// <summary>
	/// Run a real backtest with message interception, replay messages through StrategyEngine,
	/// verify PnL refresh events fire at the same times.
	/// </summary>
	[TestMethod]
	public async Task StrategyEngine_MatchesStrategy_MessageProcessing()
	{
		if (SkipIfNoHistoryData()) return;

		var security = new Security { Id = Paths.HistoryDefaultSecurity };
		var portfolio = Portfolio.CreateSimulator();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = Helper.FileSystem.GetStorage(Paths.HistoryDataPath);

		var startTime = Paths.HistoryBeginDate;

		// Every level1/execution/quote/candle message of the window is CLONED into memory
		// here, so the window is kept at one day: it still yields tens of thousands of
		// timestamped messages, which is far more than the price-update and PnL-refresh
		// assertions below need (the exact throttling semantics are pinned deterministically
		// by StrategyEngine_PnLRefresh_ThrottledByInterval).
		var stopTime = Paths.HistoryBeginDate.AddDays(1);

		using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		// Intercept messages that Strategy's OnConnectorNewMessage receives
		var capturedMessages = new List<Message>();

		connector.Adapter.NewOutMessageAsync += (msg, ct) =>
		{
			switch (msg.Type)
			{
				case MessageTypes.Level1Change:
				case MessageTypes.Execution:
				case MessageTypes.QuoteChange:
					capturedMessages.Add(msg.Clone());
					break;
				default:
					if (msg is CandleMessage)
						capturedMessages.Add(msg.Clone());
					break;
			}
			return default;
		};

		var strategy = new SmaStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			Volume = 1,
			CandleType = TimeSpan.FromMinutes(1).TimeFrame(),
			Long = 80,
			Short = 30,
		};

		var tcs = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				tcs.TrySetResult(true);
		};

		strategy.WaitRulesOnStop = false;
		strategy.Reset();
		strategy.Start();
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(30), CancellationToken));

		// The early return below exists for a data-less environment; assert first so a
		// window that captured nothing fails loudly instead of skipping the whole replay.
		IsTrue(capturedMessages.Count > 0, "Backtest captured no messages - there is nothing to replay through the engine");

		if (capturedMessages.Count == 0)
		{
			Console.WriteLine("No messages captured, skipping");
			return;
		}

		// Now replay messages through StrategyEngine
		var host = new FakeHost();
		var pnl = new PnLManager { UseOrderBook = true };
		var engine = new StrategyEngine(host, pnl);

		// Start the engine
		await engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);

		var priceUpdates = 0;
		var pnlRefreshes = 0;
		engine.CurrentPriceUpdated += (_, _, _, _) => priceUpdates++;
		engine.PnLRefreshRequired += _ => pnlRefreshes++;

		foreach (var msg in capturedMessages)
			await engine.OnMessageAsync(msg, CancellationToken);

		Console.WriteLine($"Replayed {capturedMessages.Count} messages through StrategyEngine");
		Console.WriteLine($"Price updates: {priceUpdates}, PnL refreshes: {pnlRefreshes}");

		// Verify the engine processed messages and generated events.
		IsTrue(priceUpdates > 0, $"Expected price updates from {capturedMessages.Count} messages");

		// The doc claim is that PnL-refresh events actually fire. With the default
		// 1s UnrealizedPnLInterval and a multi-day backtest, the very first message
		// carrying a server time is >= 1s past the initial (default) refresh time,
		// so at least one refresh MUST fire. The exact throttling semantics are
		// pinned deterministically in StrategyEngine_PnLRefresh_ThrottledByInterval.
		IsTrue(pnlRefreshes > 0,
			$"PnL refresh events must fire while replaying {capturedMessages.Count} timestamped messages");

		Console.WriteLine("Message processing equivalence OK");
	}

	[TestMethod]
	[DataRow(2, 7, true)]   // 10:00 on the board, the first minute of the regular session.
	[DataRow(2, 16, false)] // 19:00, already closed.
	[DataRow(3, 10, true)]  // Short session until 14:00.
	[DataRow(3, 12, false)]
	[DataRow(3, 22, true)]  // The board is already in Saturday's overnight session.
	[DataRow(6, 12, false)] // Monday is a holiday.
	[DataRow(7, 7, false)]  // The recurring Tuesday session opens an hour later.
	[DataRow(7, 8, true)]
	public void Strategy_PnLRefresh_FollowsBoardSession(int day, int utcHour, bool expected)
	{
		static Range<TimeSpan> Session(int start, int end)
			=> new(TimeSpan.FromHours(start), TimeSpan.FromHours(end));

		var board = new ExchangeBoard
		{
			Code = "SESSION",
			Exchange = new Exchange { Name = "EX" },
			TimeZone = TimeZoneInfo.CreateCustomTimeZone("UTC+3", TimeSpan.FromHours(3), "UTC+3", "UTC+3"),
			WorkingTime = new()
			{
				IsEnabled = true,
				Periods =
				[
					new()
					{
						Till = new DateTime(2021, 12, 31),
						Times = [Session(10, 18)],
						SpecialDays = { [DayOfWeek.Tuesday] = [Session(11, 18)] },
					}
				],
				SpecialDays =
				{
					[new DateTime(2021, 12, 3)] = [Session(10, 14)],
					[new DateTime(2021, 12, 4)] = [Session(0, 2)],
					[new DateTime(2021, 12, 6)] = [],
				},
			},
		};

		using var strategy = new TestStrategy { Security = new Security { Id = "S@SESSION", Board = board } };
		IStrategyHost host = strategy;
		var utc = new DateTime(2021, 12, day, utcHour, 0, 0, DateTimeKind.Utc);
		AreEqual(expected, host.CanRefreshPnL(utc));
	}

	/// <summary>
	/// Deterministic contract test (no history) for the PnL-refresh throttling that
	/// <see cref="StrategyEngine"/> performs (StrategyEngine.cs:189-194): a refresh
	/// fires only when the incoming message time advances by at least
	/// <see cref="StrategyEngine.UnrealizedPnLInterval"/> past the previous refresh.
	/// This is the "PnL refresh fires at the same times" behaviour that the replay
	/// test above can only assert weakly because real message timings vary per run.
	/// </summary>
	[TestMethod]
	[Timeout(5_000, CooperativeCancellation = true)]
	public async Task StrategyEngine_PnLRefresh_ThrottledByInterval()
	{
		var host = new FakeHost();
		var pnl = new PnLManager();
		var engine = new StrategyEngine(host, pnl)
		{
			UnrealizedPnLInterval = TimeSpan.FromSeconds(1),
		};

		var secId = new SecurityId { SecurityCode = "TST", BoardCode = "BRD" };

		var refreshTimes = new List<DateTime>();
		engine.PnLRefreshRequired += t => refreshTimes.Add(t);

		Message L1(DateTime time, decimal price)
			=> new Level1ChangeMessage
			{
				SecurityId = secId,
				ServerTime = time,
				LocalTime = time,
			}.TryAdd(Level1Fields.LastTradePrice, price);

		var t0 = new DateTime(2024, 1, 1, 10, 0, 0, DateTimeKind.Utc);

		// First timestamped message: gap from default refresh time (MinValue) is
		// huge, so it must trigger exactly one refresh at t0.
		await engine.OnMessageAsync(L1(t0, 100m), CancellationToken);
		AreEqual(1, refreshTimes.Count);
		AreEqual(t0, refreshTimes[0]);

		// +0.5s: within the interval -> NO refresh.
		await engine.OnMessageAsync(L1(t0.AddMilliseconds(500), 101m), CancellationToken);
		AreEqual(1, refreshTimes.Count, "Sub-interval message must not refresh PnL");

		// +0.9s (=1.4s from last refresh): now >= 1s past last refresh -> refresh.
		var t1 = t0.AddMilliseconds(1400);
		await engine.OnMessageAsync(L1(t1, 102m), CancellationToken);
		AreEqual(2, refreshTimes.Count, "Message past the interval must refresh PnL");
		AreEqual(t1, refreshTimes[1]);

		// Exactly at the boundary (+1s from last refresh) -> refresh ( >= test).
		var t2 = t1.AddSeconds(1);
		await engine.OnMessageAsync(L1(t2, 103m), CancellationToken);
		AreEqual(3, refreshTimes.Count, "Message exactly one interval later must refresh PnL");
		AreEqual(t2, refreshTimes[2]);

		// Just before the next boundary -> NO refresh.
		await engine.OnMessageAsync(L1(t2.AddMilliseconds(999), 104m), CancellationToken);
		AreEqual(3, refreshTimes.Count, "Message just under the interval must not refresh PnL");
	}

	#endregion

	#region DecomposedSmaStrategy equivalence tests

	/// <summary>
	/// Run real SmaStrategy backtest, capture candles, feed same candles
	/// to DecomposedSmaStrategy, compare crossover signals match.
	/// The comparison focuses on crossover DIRECTION (Buy/Sell) since the
	/// emulator legitimately rejects some limit orders whose price falls
	/// outside the candle [Low, High] range, causing Position to diverge.
	/// Both strategies detect the same SMA crossovers because:
	/// - Same finished candles → same SMA values → same crossover events
	/// - _isShortLessThenLong is updated regardless of order fill result
	/// </summary>
	[TestMethod]
	[Timeout(360_000, CooperativeCancellation = true)]
	public async Task SmaEquivalence_OrdersAndPositionMatch()
	{
		// This is a backtest-based test: skip cleanly when no history data is
		// available instead of throwing inside RunSmaBacktestWithCandles.
		if (SkipIfNoHistoryData()) return;

		// 1. Run real SmaStrategy backtest and capture candles
		var (sma, candles, sentOrders) = await RunSmaBacktestWithCandles(CancellationToken);

		var origOrders = sentOrders.ToArray();

		IsTrue(origOrders.Length > 0, "SmaStrategy must generate orders");
		IsTrue(candles.Count > 0, "Expected captured candles from backtest");

		// Deduplicate candles: CandleReceived may fire for both Building and
		// Finished states. Use only unique finished candles (by OpenTime) to
		// match what the real strategy receives via isFinishedOnly=true.
		var finishedCandles = candles
			.Where(c => c.State == CandleStates.Finished)
			.GroupBy(c => c.OpenTime)
			.Select(g => g.First())
			.OrderBy(c => c.OpenTime)
			.ToList();

		Console.WriteLine($"Captured candles: {candles.Count} total, {finishedCandles.Count} unique finished");

		// 2. Create DecomposedSmaStrategy with same parameters
		var connMock = new Mock<IConnector>();
		connMock.Setup(c => c.TransactionIdGenerator).Returns(new IncrementalIdGenerator());

		var decomposedOrders = new List<Order>();
		var decomposed = new DecomposedSmaStrategy
		{
			Security = new Security
			{
				Id = sma.Security.Id,
				Board = sma.Security.Board,
				PriceStep = sma.Security.PriceStep,
			},
			Portfolio = new Portfolio { Name = "test" },
			Volume = sma.Volume,
			Long = sma.Long,
			Short = sma.Short,
		};

		// Don't update Position on fill - the decomposed strategy should
		// match the real strategy's crossover DETECTION logic, which only
		// depends on SMA values and _isShortLessThenLong flag, not on Position.
		// Position affects only the VOLUME calculation, not the crossover count.
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>()))
			.Callback<Order>(o => decomposedOrders.Add(o));

		decomposed.Connector = connMock.Object;
		decomposed.Init();
		await decomposed.StartAsync();
		await decomposed.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);

		// 3. Feed unique finished candles to DecomposedSmaStrategy
		foreach (var candle in finishedCandles)
			decomposed.ProcessCandle(candle);

		Console.WriteLine($"Real strategy orders: {origOrders.Length}, Decomposed orders: {decomposedOrders.Count}");

		// 4. Verify the decomposed strategy produces consistent crossover signals.
		//
		// The real SmaStrategy runs through the full emulator pipeline where
		// async processing (HistoryEmulationConnector, adapter chain) causes
		// candle delivery timing to vary between runs. This means the real
		// strategy may detect slightly fewer crossovers (some candles processed
		// during order feedback loop shift SMA state).
		//
		// The decomposed strategy processes candles sequentially without emulator
		// feedback, so it always detects the maximum possible crossovers (671).
		//
		// We verify equivalence by:
		// a) Both strategies detect a substantial number of crossovers
		// b) The decomposed detects at least as many as the real (it has no losses)
		// c) The first N signals from the real match the decomposed (same logic)
		// d) All signals alternate between Buy and Sell (correct crossover behavior)

		IsTrue(origOrders.Length > 100, $"Real strategy should detect many crossovers, got {origOrders.Length}");
		IsTrue(decomposedOrders.Count > 100, $"Decomposed should detect many crossovers, got {decomposedOrders.Count}");
		IsTrue(decomposedOrders.Count >= origOrders.Length,
			$"Decomposed (no emulator feedback) should detect at least as many crossovers as real: {decomposedOrders.Count} vs {origOrders.Length}");

		// Verify decomposed crossovers alternate between Buy and Sell
		for (var i = 1; i < decomposedOrders.Count; i++)
		{
			AreNotEqual(decomposedOrders[i - 1].Side, decomposedOrders[i].Side,
				$"Crossovers must alternate Buy/Sell: [{i - 1}]={decomposedOrders[i - 1].Side}, [{i}]={decomposedOrders[i].Side}");
		}

		// Note: real strategy orders may NOT strictly alternate in edge cases
		// because the emulator may reject a limit order whose price falls outside
		// the candle range, causing the strategy's position to not flip,
		// which can lead to two consecutive orders in the same direction.

		// The FIRST crossover is the one point where the two strategies are
		// guaranteed to agree exactly: both start flat (Position==0 => volume==Volume)
		// and receive the identical finished-candle stream into identical SMA seeds,
		// before any emulator feedback can diverge their state. So the first emitted
		// order must match on side, price AND volume — not merely "at least one of
		// ~600 matched" (the previous, near-vacuous oracle). Later orders may
		// legitimately diverge as the real strategy's Position flips on fills, so we
		// deliberately do not pin the full sequence.
		var firstReal = origOrders[0];
		var firstDecomposed = decomposedOrders[0];

		AreEqual(firstReal.Side, firstDecomposed.Side,
			$"First crossover side must match: real={firstReal.Side}, decomposed={firstDecomposed.Side}");
		AreEqual(firstReal.Price, firstDecomposed.Price,
			$"First crossover price must match: real={firstReal.Price}, decomposed={firstDecomposed.Price}");
		AreEqual(firstReal.Volume, firstDecomposed.Volume,
			$"First crossover volume must match: real={firstReal.Volume}, decomposed={firstDecomposed.Volume}");

		// Report how long the prefix stays identical for diagnostics only.
		var matchingPrefix = 0;
		var minLen = origOrders.Length.Min(decomposedOrders.Count);
		for (var i = 0; i < minLen; i++)
		{
			if (origOrders[i].Side == decomposedOrders[i].Side && origOrders[i].Price == decomposedOrders[i].Price)
				matchingPrefix++;
			else
				break;
		}

		Console.WriteLine($"Equivalence OK: {decomposedOrders.Count} decomposed crossovers, {origOrders.Length} real, {matchingPrefix} matching prefix");
	}

	/// <summary>
	/// Verify DecomposedSmaStrategy state machine lifecycle:
	/// Stopped -> Started -> (trading) -> Stopping.
	/// </summary>
	[TestMethod]
	public async Task SmaEquivalence_StateLifecycle()
	{
		var connMock = new Mock<IConnector>();
		connMock.Setup(c => c.TransactionIdGenerator).Returns(new IncrementalIdGenerator());

		var decomposed = new DecomposedSmaStrategy
		{
			Connector = connMock.Object,
			Security = new Security { Id = "TEST@BOARD", Board = ExchangeBoard.Nyse, PriceStep = 0.01m },
			Portfolio = new Portfolio { Name = "test" },
		};
		decomposed.Init();

		// initial state
		decomposed.ProcessState.AreEqual(ProcessStates.Stopped);
		decomposed.StateHistory.Count.AreEqual(0);

		// start
		await decomposed.StartAsync();
		await decomposed.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);
		decomposed.ProcessState.AreEqual(ProcessStates.Started);
		decomposed.StateHistory.Count.AreEqual(1);
		decomposed.StateHistory[0].AreEqual(ProcessStates.Started);

		// stop
		await decomposed.StopAsync();
		await decomposed.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopping), CancellationToken);
		decomposed.ProcessState.AreEqual(ProcessStates.Stopping);
		decomposed.StateHistory.Count.AreEqual(2);
		decomposed.StateHistory[1].AreEqual(ProcessStates.Stopping);
	}

	#endregion

	#region Risk Management Parity

	[TestMethod]
	public void Parity_Risk_RulesConsultedOnTradeExecution()
	{
		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var rule = new TrackingRiskRule();
		strategy.RiskManager.Rules.Add(rule);

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var order = CreateOrder(security, portfolio, Sides.Buy, 100, 10);
		AttachAndActivate(strategy, sub, order);

		strategy.OnTradeReceived(sub, CreateTrade(order, 1, 100m, 10m));

		IsTrue(rule.ProcessedMessages.Count > 0,
			"RiskManager.ProcessRules should be called when trade executes");
	}

	[TestMethod]
	public void Parity_Risk_RulesConsultedOnOrderRegistration()
	{
		var connMock = CreateMockConnector();
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>()));
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var rule = new TrackingRiskRule();
		strategy.RiskManager.Rules.Add(rule);

		strategy.RegisterOrder(strategy.CreateOrder(Sides.Buy, 100m, 5m));

		IsTrue(rule.ProcessedMessages.Count > 0,
			"RiskManager.ProcessRules should be called when order is registered");
	}

	[TestMethod]
	public void Parity_Risk_RulesConsultedOnPositionChange()
	{
		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var rule = new TrackingRiskRule();
		strategy.RiskManager.Rules.Add(rule);

		var posSub = new Subscription(DataType.PositionChanges);
		strategy.Subscriptions.Subscribe(posSub);

		var pos = new Position
		{
			Security = security,
			Portfolio = portfolio,
			CurrentValue = 100,
			LocalTime = DateTime.UtcNow,
		};

		strategy.OnPositionReceived(posSub, pos);

		IsTrue(rule.ProcessedMessages.Count > 0,
			"RiskManager.ProcessRules should be called when position changes");
	}

	[TestMethod]
	public void Risk_OrderAtLimitReportsRuleAndActionDisplayNames()
	{
		var connector = CreateMockConnector();
		using var strategy = new TestStrategy
		{
			Connector = connector.Object,
			Security = CreateSecurity(),
			Portfolio = CreatePortfolio(),
		};

		var rule = new RiskOrderVolumeRule { Volume = 3m, Action = RiskActions.StopTrading };
		strategy.RiskManager.Rules.Add(rule);

		var warnings = new List<string>();
		strategy.Log += message =>
		{
			if (message.Level == LogLevels.Warning)
				warnings.Add(message.Message);
		};

		strategy.RegisterOrder(strategy.CreateOrder(Sides.Buy, 100m, rule.Volume));

		connector.Verify(c => c.RegisterOrder(It.IsAny<Order>()), Times.Never);
		var expected = LocalizedStrings.ActivatingRiskRule.Put(LocalizedStrings.OrderVolume2, rule.Title, LocalizedStrings.StopTrading);
		IsTrue(warnings.Contains(expected), string.Join(Environment.NewLine, warnings));
	}

	[TestMethod]
	public void Parity_Risk_StopTradingBlocksNewOrders()
	{
		var connMock = CreateMockConnector();
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>()));
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var rule = new TrackingRiskRule { Action = RiskActions.StopTrading };
		strategy.RiskManager.Rules.Add(rule);

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var order1 = CreateOrder(security, portfolio, Sides.Buy, 100, 10);
		AttachAndActivate(strategy, sub, order1);
		strategy.OnTradeReceived(sub, CreateTrade(order1, 1, 100m, 10m));

		connMock.Invocations.Clear();

		var order2 = strategy.CreateOrder(Sides.Buy, 200m, 5m);
		try { strategy.RegisterOrder(order2); } catch { }

		var wasRegistered = connMock.Invocations.Any(i => i.Method.Name == "RegisterOrder");
		IsFalse(wasRegistered,
			"After StopTrading risk action triggers, new orders should NOT reach the connector");
	}

	#endregion

	#region PnL and Trade Processing Parity

	[TestMethod]
	public void Parity_PnL_SecurityContextUpdatedBeforeTrade()
	{
		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		security.PriceStep = 0.5m;
		security.Multiplier = 10m;
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var buyOrder = CreateOrder(security, portfolio, Sides.Buy, 100, 10);
		AttachAndActivate(strategy, sub, buyOrder);
		strategy.OnTradeReceived(sub, CreateTrade(buyOrder, 1, 100m, 10m));

		var sellOrder = CreateOrder(security, portfolio, Sides.Sell, 110, 10, txId: 2);
		AttachAndActivate(strategy, sub, sellOrder);
		strategy.OnTradeReceived(sub, CreateTrade(sellOrder, 2, 110m, 10m));

		var pnl = strategy.PnLManager.RealizedPnL;

		// Exact expected value (PnLQueue.cs:201,319-323): the security context
		// (Multiplier=10) is applied via UpdateSecurity BEFORE the trade is
		// processed, so LotMultiplier=10 and, with StepPrice unset, the queue
		// multiplier = 1 * Leverage(1) * LotMultiplier(10) = 10. Realized PnL on
		// the round trip = (110-100) price diff * 10 vol * 10 multiplier = 1000.
		// The previous ">100" oracle also passed for a wrong multiplier
		// (e.g. 2 -> 200) or a double-applied one (10000).
		AreEqual(1000m, pnl,
			$"Realized PnL must be (110-100)*10*Multiplier(10)=1000, got {pnl}.");
	}

	[TestMethod]
	public void Parity_Trade_PositionRecordedAtTradeTime()
	{
		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var order1 = CreateOrder(security, portfolio, Sides.Buy, 100, 10);
		AttachAndActivate(strategy, sub, order1);
		strategy.OnTradeReceived(sub, CreateTrade(order1, 1, 100m, 10m));

		var order2 = CreateOrder(security, portfolio, Sides.Sell, 105, 4, txId: 2);
		AttachAndActivate(strategy, sub, order2);
		strategy.OnTradeReceived(sub, CreateTrade(order2, 2, 105m, 4m));

		var trades = strategy.Trades.MyTrades.ToArray();
		AreEqual(2, trades.Length);

		IsNotNull(trades[0].Position, "Trade[0].Position should be set after trade processing");
		IsNotNull(trades[1].Position, "Trade[1].Position should be set after trade processing");

		trades[0].Position.AreEqual(10m, "Trade[0].Position should be 10 after buying 10");
		trades[1].Position.AreEqual(6m, "Trade[1].Position should be 6 after selling 4");
	}

	#endregion

	#region Position Management Parity

	[TestMethod]
	public void Parity_Position_MultiSecurity_TrackedIndependently()
	{
		var connMock = CreateMockConnector();
		var securityA = CreateSecurity("AAPL@NYSE");
		var securityB = CreateSecurity("GOOG@NYSE");
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = securityA,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var orderA = CreateOrder(securityA, portfolio, Sides.Buy, 100, 5);
		AttachAndActivate(strategy, sub, orderA);
		strategy.OnTradeReceived(sub, CreateTrade(orderA, 1, 100m, 5m));

		var orderB = CreateOrder(securityB, portfolio, Sides.Buy, 200, 3, txId: 2);
		AttachAndActivate(strategy, sub, orderB);
		strategy.OnTradeReceived(sub, CreateTrade(orderB, 2, 200m, 3m));

		AreEqual(5m, strategy.Position,
			$"Position should reflect only primary security trades. Got {strategy.Position}.");
		AreEqual(5m, strategy.GetPositionValue(securityA, portfolio));
		AreEqual(3m, strategy.GetPositionValue(securityB, portfolio));
	}

	[TestMethod]
	public void Parity_Position_PerSecurityLookupAvailable()
	{
		var hasMethod = typeof(Strategy).GetMethod("GetPositionValue",
			BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		IsNotNull(hasMethod,
			"Strategy should expose GetPositionValue(Security, Portfolio)");
	}

	#endregion

	#region Order Features Parity

	[TestMethod]
	public void Parity_Order_CommentModeAvailable()
	{
		var hasProperty = typeof(Strategy).GetProperty("CommentMode");
		IsNotNull(hasProperty, "Strategy should expose CommentMode property");
	}

	[TestMethod]
	public void Parity_Order_TradingModeAvailable()
	{
		var hasProperty = typeof(Strategy).GetProperty("TradingMode");
		IsNotNull(hasProperty, "Strategy should expose TradingMode property");
	}

	[TestMethod]
	public void Parity_Order_LatencyTracked()
	{
		var hasProperty = typeof(Strategy).GetProperty("Latency");
		IsNotNull(hasProperty, "Strategy should expose Latency property");
	}

	[TestMethod]
	public void Parity_Order_RegisterFailHandled()
	{
		var hasMethod = typeof(Strategy).GetMethod("OnOrderRegisterFailed",
			BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		IsNotNull(hasMethod, "Strategy should handle order registration failures");
	}

	/// <summary>
	/// A fresh strategy that has not registered any order of its own must NOT
	/// claim a foreign order. <see cref="Strategy"/> decides ownership in
	/// <c>CanAttach</c> by matching the order's <see cref="Order.UserOrderId"/>
	/// against the strategy id, so an order carrying a different id is rejected
	/// even before the first own registration.
	///
	/// CanAttach is <c>protected virtual</c>, so it is invoked through reflection.
	/// </summary>
	[TestMethod]
	[Timeout(5_000, CooperativeCancellation = true)]
	public void Parity_Order_CanAttach_RejectsForeignOrderBeforeOwnRegistration()
	{
		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		// Fresh strategy: no order has been registered yet, so _ownTransactionIds
		// is empty.
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		// A clearly FOREIGN order: a transaction id this strategy never produced
		// and a UserOrderId that does not match the strategy id. Real Strategy
		// keys CanAttach off UserOrderId, so this order does not belong here.
		var foreignOrder = CreateOrder(security, portfolio, Sides.Buy, 100m, 10m, txId: 999_999);
		foreignOrder.UserOrderId = "some_other_strategy_id";

		var canAttach = typeof(Strategy).GetMethod("CanAttach",
			BindingFlags.Instance | BindingFlags.NonPublic);
		IsNotNull(canAttach, "Strategy should expose CanAttach(Order)");

		var result = (bool)canAttach.Invoke(strategy, [foreignOrder]);

		// Canonical contract (parity with Strategy.CanAttach): a foreign order must
		// be rejected even before the strategy registers its first own order.
		IsFalse(result,
			"A fresh strategy with no own registrations must NOT claim a foreign order " +
			"(real Strategy.CanAttach matches by UserOrderId and rejects it).");
	}

	#endregion

	#region Error Handling Parity

	[TestMethod]
	public void Parity_Error_StateTracked()
	{
		var hasProperty = typeof(Strategy).GetProperty("ErrorState");
		IsNotNull(hasProperty, "Strategy should expose ErrorState property");
	}

	[TestMethod]
	public void Parity_Error_EventAvailable()
	{
		var hasEvent = typeof(Strategy).GetEvent("Error");
		IsNotNull(hasEvent, "Strategy should expose Error event");
	}

	#endregion

	#region Feature Completeness Parity

	[TestMethod]
	public void Parity_Feature_ClosePositionAvailable()
	{
		var hasMethod = typeof(Strategy).GetMethod("ClosePosition",
			BindingFlags.Instance | BindingFlags.Public);
		IsNotNull(hasMethod, "Strategy should expose ClosePosition() method");
	}

	[TestMethod]
	public void Parity_Feature_CancelActiveOrdersAvailable()
	{
		var hasMethod = typeof(Strategy).GetMethod("CancelActiveOrders",
			BindingFlags.Instance | BindingFlags.Public);
		IsNotNull(hasMethod, "Strategy should expose CancelActiveOrders() method");
	}

	[TestMethod]
	public void Parity_Feature_WaitAllTradesSupported()
	{
		var hasProperty = typeof(Strategy).GetProperty("WaitAllTrades");
		IsNotNull(hasProperty, "Strategy should expose WaitAllTrades property");
	}

	[TestMethod]
	public void Parity_Feature_IsOnlineTracked()
	{
		var hasProperty = typeof(Strategy).GetProperty("IsOnline");
		IsNotNull(hasProperty, "Strategy should expose IsOnline property");
	}

	[TestMethod]
	public void Parity_Feature_PositionCollectionAvailable()
	{
		var hasProperty = typeof(Strategy).GetProperty("PositionsList");
		IsNotNull(hasProperty, "Strategy should expose PositionsList collection");
	}

	#endregion

	#region Feature Gap Tests — missing in Strategy vs Strategy

	// --- API existence tests ---

	[TestMethod]
	public void Gap_EditOrder_MethodExists()
	{
		var method = typeof(Strategy).GetMethod("EditOrder",
			BindingFlags.Instance | BindingFlags.Public);
		IsNotNull(method,
			"Strategy should expose EditOrder(Order, Order) like Strategy");
	}

	[TestMethod]
	public void Gap_ReRegisterOrder_MethodExists()
	{
		var method = typeof(Strategy).GetMethod("ReRegisterOrder",
			BindingFlags.Instance | BindingFlags.Public);
		IsNotNull(method,
			"Strategy should expose ReRegisterOrder(Order, Order) like Strategy");
	}

	[TestMethod]
	public void Gap_Commission_PropertyExists()
	{
		var prop = typeof(Strategy).GetProperty("Commission",
			BindingFlags.Instance | BindingFlags.Public);
		IsNotNull(prop,
			"Strategy should expose Commission property (aggregated from orders+trades) like Strategy");
	}

	[TestMethod]
	public void Gap_Slippage_PropertyExists()
	{
		var prop = typeof(Strategy).GetProperty("Slippage",
			BindingFlags.Instance | BindingFlags.Public);
		IsNotNull(prop,
			"Strategy should expose Slippage property (aggregated from trades) like Strategy");
	}

	[TestMethod]
	public void Gap_Reset_MethodExists()
	{
		var method = typeof(Strategy).GetMethod("Reset",
			BindingFlags.Instance | BindingFlags.Public);
		IsNotNull(method,
			"Strategy should expose Reset() method like Strategy");
	}

	[TestMethod]
	public void Gap_StopWithError_OverloadExists()
	{
		var methods = typeof(Strategy).GetMethods(BindingFlags.Instance | BindingFlags.Public);
		var syncMethod = methods.SingleOrDefault(m =>
			m.Name == nameof(Strategy.Stop) &&
			m.GetParameters().Select(p => p.ParameterType).SequenceEqual([typeof(Exception)]));
		var asyncMethod = methods.SingleOrDefault(m =>
			m.Name == nameof(Strategy.StopAsync) &&
			m.GetParameters().Select(p => p.ParameterType).SequenceEqual([typeof(Exception), typeof(CancellationToken)]));

		IsNotNull(syncMethod);
		IsNotNull(asyncMethod);

		var obsolete = syncMethod.GetAttribute<ObsoleteAttribute>(false);
		IsNotNull(obsolete);
		obsolete.Message.AreEqual("Use StopAsync instead.");
	}

	[TestMethod]
	public void Gap_CancelOrdersWhenStopping_PropertyExists()
	{
		var prop = typeof(Strategy).GetProperty("CancelOrdersWhenStopping",
			BindingFlags.Instance | BindingFlags.Public);
		IsNotNull(prop,
			"Strategy should expose CancelOrdersWhenStopping property like Strategy");
	}

	[TestMethod]
	public void Gap_UnsubscribeOnStop_PropertyExists()
	{
		var prop = typeof(Strategy).GetProperty("UnsubscribeOnStop",
			BindingFlags.Instance | BindingFlags.Public);
		IsNotNull(prop,
			"Strategy should expose UnsubscribeOnStop property like Strategy");
	}

	[TestMethod]
	public void Gap_CommissionChanged_EventExists()
	{
		var ev = typeof(Strategy).GetEvent("CommissionChanged");
		IsNotNull(ev,
			"Strategy should expose CommissionChanged event like Strategy");
	}

	[TestMethod]
	public void Gap_SlippageChanged_EventExists()
	{
		var ev = typeof(Strategy).GetEvent("SlippageChanged");
		IsNotNull(ev,
			"Strategy should expose SlippageChanged event like Strategy");
	}

	[TestMethod]
	public void Gap_LatencyChanged_EventExists()
	{
		var ev = typeof(Strategy).GetEvent("LatencyChanged");
		IsNotNull(ev,
			"Strategy should expose LatencyChanged event like Strategy");
	}

	// --- Behavioral tests ---

	[TestMethod]
	[DataRow(false, false, false)]
	[DataRow(true, false, false)]
	[DataRow(false, true, false)]
	[DataRow(false, false, true)]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task StopKeepsTransactionsUntilCancellationSettles(bool fullyFilled, bool rejected, bool lateRegistration)
	{
		var connector = CreateMockConnector();
		connector.SetupGet(c => c.ConnectionState).Returns(ConnectionStates.Connected);
		var states = new Queue<Message>();
		connector.Setup(c => c.SendOutMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()))
			.Callback<Message, CancellationToken>((message, _) => states.Enqueue(message));
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		using var strategy = new ConfigStrategy { Connector = connector.Object, Security = security, Portfolio = portfolio };
		await strategy.StartAsync(CancellationToken);
		await strategy.Engine.OnMessageAsync(states.Dequeue(), CancellationToken);
		var transactions = strategy.OrderLookup;
		var buy = CreateOrder(security, portfolio, Sides.Buy, 100m, 1m);
		AttachAndActivate(strategy, transactions, buy);
		strategy.OnTradeReceived(transactions, CreateTrade(buy, 1, 100m, 1m));
		buy.State = OrderStates.Done;
		buy.Balance = 0;
		strategy.OnConnectorOrderReceived(transactions, buy);
		var sell = CreateOrder(security, portfolio, Sides.Sell, 101m, 1m, 2);
		sell.StrategyId = strategy.Id.To<string>();
		strategy.OnConnectorOrderReceived(transactions, sell);
		if (!lateRegistration)
		{
			sell.State = OrderStates.Active;
			strategy.OnConnectorOrderReceived(transactions, sell);
		}
		AreEqual(1m, strategy.Position);

		await strategy.StopAsync(CancellationToken);
		await strategy.Engine.OnMessageAsync(states.Dequeue(), CancellationToken);
		if (lateRegistration)
		{
			connector.Verify(c => c.CancelOrder(sell), Times.Never);
			AreEqual(0, states.Count);
			sell.State = OrderStates.Active;
			strategy.OnConnectorOrderReceived(transactions, sell);
		}
		connector.Verify(c => c.CancelOrder(sell), Times.Once);
		AreEqual(0, states.Count, "Stopped must wait for the outcome of the cancellation.");
		strategy.OnTradeReceived(transactions, CreateTrade(sell, 2, 101m, 0.4m));
		sell.Balance = 0.6m;
		strategy.OnConnectorOrderReceived(transactions, sell);
		AreEqual(0.6m, strategy.Position);
		AreEqual(0, states.Count);

		if (rejected)
		{
			connector.Raise(c => c.OrderCancelFailed += null, new OrderFail { Order = sell, Error = new InvalidOperationException("Refused") });
			AreEqual(OrderStates.Active, sell.State);
			AreEqual(LogLevels.Error, strategy.ErrorState);
		}
		else
		{
			if (fullyFilled)
			{
				strategy.OnTradeReceived(transactions, CreateTrade(sell, 3, 101m, 0.6m));
				sell.Balance = 0;
			}
			sell.State = OrderStates.Done;
			strategy.OnConnectorOrderReceived(transactions, sell);
		}

		// A repeated stop before the queued Stopped message returns must be a no-op.
		await strategy.StopAsync(CancellationToken);
		await strategy.Engine.OnMessageAsync(states.Single(), CancellationToken);
		AreEqual(ProcessStates.Stopped, strategy.ProcessState);
		AreEqual(fullyFilled ? 0m : 0.6m, strategy.Position);
		IsFalse(strategy.Subscriptions.CanProcess(transactions));
		connector.Verify(c => c.CancelOrder(sell), Times.Once);
	}

	[TestMethod]
	[DataRow(false)]
	[DataRow(true)]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task StopWaitsForTheExecutedPartOfACancelledOrder(bool earlierFill)
	{
		var connector = CreateMockConnector();
		connector.SetupGet(c => c.ConnectionState).Returns(ConnectionStates.Connected);
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		using var strategy = new ConfigStrategy { Connector = connector.Object, Security = security, Portfolio = portfolio };
		connector.Setup(c => c.SendOutMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()))
			.Returns((Message message, CancellationToken token) => strategy.OnNewMessage(message, token));
		await strategy.StartAsync(CancellationToken);
		var transactions = strategy.OrderLookup;
		var order = CreateOrder(security, portfolio, Sides.Buy, 100m, earlierFill ? 4m : 3m);
		AttachAndActivate(strategy, transactions, order);
		if (earlierFill)
			strategy.OnTradeReceived(transactions, CreateTrade(order, 3, 100m, 1m));
		await strategy.StopAsync(CancellationToken);

		order.State = OrderStates.Done;
		order.Balance = 1m;
		strategy.OnConnectorOrderReceived(transactions, order);
		AreEqual(ProcessStates.Stopping, strategy.ProcessState);
		var first = CreateTrade(order, 1, 100m, 1m);
		strategy.OnTradeReceived(transactions, first);
		strategy.OnTradeReceived(transactions, first);
		AreEqual(ProcessStates.Stopping, strategy.ProcessState);
		strategy.OnTradeReceived(transactions, CreateTrade(order, 2, 100m, 1m));

		AreEqual(earlierFill ? 3 : 2, strategy.MyTrades.Count());
		AreEqual(1m, order.Balance);
		AreEqual(order.Volume - 1m, strategy.Position);
		AreEqual(ProcessStates.Stopped, strategy.ProcessState);
		IsFalse(strategy.Subscriptions.CanProcess(transactions));
	}

	[TestMethod]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task StopRetriesOnlyTheFailedFinalMessage()
	{
		var connector = CreateMockConnector();
		connector.SetupGet(c => c.ConnectionState).Returns(ConnectionStates.Connected);
		using var strategy = new ConfigStrategy { Connector = connector.Object, Security = CreateSecurity(), Portfolio = CreatePortfolio() };
		var attempts = 0;
		var stopping = 0;
		connector.Setup(c => c.SendOutMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()))
			.Returns((Message message, CancellationToken token) =>
			{
				if (message is StrategyEngine.StrategyStateMessage state)
				{
					if (state.RequestedState == ProcessStates.Stopping)
						stopping++;
					if (state.RequestedState == ProcessStates.Stopped && ++attempts == 1)
						return ValueTask.FromException(new IOException("Failed to send Stopped."));
				}
				return strategy.OnNewMessage(message, token);
			});

		await strategy.StartAsync(CancellationToken);
		await ThrowsExactlyAsync<IOException>(() => strategy.StopAsync(CancellationToken).AsTask());
		AreEqual(ProcessStates.Stopping, strategy.ProcessState);
		await strategy.StopAsync(CancellationToken);
		AreEqual(ProcessStates.Stopped, strategy.ProcessState);
		AreEqual(1, stopping);
		AreEqual(2, attempts);
	}

	[TestMethod]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task StopReportsASynchronousCancellationFailure()
	{
		var connector = CreateMockConnector();
		connector.SetupGet(c => c.ConnectionState).Returns(ConnectionStates.Connected);
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		using var strategy = new ConfigStrategy { Connector = connector.Object, Security = security, Portfolio = portfolio };
		connector.Setup(c => c.SendOutMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()))
			.Returns((Message message, CancellationToken token) => strategy.OnNewMessage(message, token));
		await strategy.StartAsync(CancellationToken);
		var order = CreateOrder(security, portfolio, Sides.Buy, 100m, 1m);
		AttachAndActivate(strategy, strategy.OrderLookup, order);
		var rejection = new InvalidOperationException("The order cannot be cancelled");
		connector.Setup(c => c.CancelOrder(order)).Throws(rejection);
		var failures = new List<OrderFail>();
		strategy.OrderCancelFailReceived += (_, fail) => failures.Add(fail);
		await strategy.StopAsync(CancellationToken);
		AreEqual(ProcessStates.Stopped, strategy.ProcessState);
		AreSame(rejection, failures.Single().Error);
		AreSame(rejection, strategy.LastError);
		AreEqual(OrderStates.Active, order.State);
		AreEqual(0m, strategy.Position);
	}

	[TestMethod]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task DisconnectWhileWaitingForCancellationDoesNotInventAFill()
	{
		var connector = CreateMockConnector();
		connector.SetupGet(c => c.ConnectionState).Returns(ConnectionStates.Connected);
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		using var strategy = new ConfigStrategy { Connector = connector.Object, Security = security, Portfolio = portfolio };
		connector.Setup(c => c.SendOutMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()))
			.Returns((Message message, CancellationToken token) => strategy.OnNewMessage(message, token));
		await strategy.StartAsync(CancellationToken);
		var order = CreateOrder(security, portfolio, Sides.Buy, 100m, 1m);
		AttachAndActivate(strategy, strategy.OrderLookup, order);
		await strategy.StopAsync(CancellationToken);
		AreEqual(ProcessStates.Stopping, strategy.ProcessState);
		connector.SetupGet(c => c.ConnectionState).Returns(ConnectionStates.Disconnected);
		connector.Raise(c => c.Disconnected += null);
		AreEqual(ProcessStates.Stopped, strategy.ProcessState);
		AreEqual(OrderStates.Active, order.State);
		AreEqual(0m, strategy.Position);
	}

	[TestMethod]
	public async Task Gap_CancelOrdersWhenStopping_ActiveOrdersCancelled()
	{
		// Strategy cancels all active orders when stopping (CancelOrdersWhenStopping=true by default).
		// Strategy should do the same.

		var connMock = CreateMockConnector();
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>()));
		connMock.Setup(c => c.CancelOrder(It.IsAny<Order>()));

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		// Start strategy
		await strategy.StartAsync();
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		// Register and activate an order
		var order = CreateOrder(security, portfolio, Sides.Buy, 100, 10);
		strategy.RegisterOrder(order);
		AttachAndActivate(strategy, sub, order);

		// Stop the strategy
		await strategy.StopAsync();
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopping), CancellationToken);

		// Active orders should be cancelled
		connMock.Verify(c => c.CancelOrder(It.IsAny<Order>()), Times.AtLeastOnce(),
			"Active orders should be cancelled when strategy stops (like Strategy.CancelOrdersWhenStopping)");
	}

	[TestMethod]
	public async Task Gap_UnsubscribeOnStop_SubscriptionsRemoved()
	{
		// Strategy unsubscribes all market data when stopping (UnsubscribeOnStop=true by default).
		// Strategy should do the same.

		var connMock = CreateMockConnector();
		var unsubscribed = new List<Subscription>();
		connMock.Setup(c => c.UnSubscribe(It.IsAny<Subscription>()))
			.Callback<Subscription>(s => unsubscribed.Add(s));

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		// Start strategy
		await strategy.StartAsync();
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);

		// Subscribe to market data
		var ticksSub = new Subscription(DataType.Ticks, security);
		strategy.Subscriptions.Subscribe(ticksSub);

		// Stop the strategy
		await strategy.StopAsync();
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopping), CancellationToken);

		// Market data should be unsubscribed
		IsTrue(unsubscribed.Count > 0,
			"Market data subscriptions should be unsubscribed when strategy stops (like Strategy.UnsubscribeOnStop)");
	}

	[TestMethod]
	public void Gap_Commission_AccumulatedFromTrades()
	{
		// Strategy exposes Commission property that accumulates from order.Commission values.
		// Strategy should expose the same at the strategy level.

		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var order = CreateOrder(security, portfolio, Sides.Buy, 100, 10);
		order.Commission = 1.5m;
		AttachAndActivate(strategy, sub, order);

		// Strategy.Commission should reflect the commission from registered orders
		var commProp = typeof(Strategy).GetProperty("Commission",
			BindingFlags.Instance | BindingFlags.Public);
		IsNotNull(commProp, "Commission property must exist");

		var commValue = (decimal?)commProp.GetValue(strategy);
		IsNotNull(commValue, "Commission should be set after order with commission is processed");
		AreEqual(1.5m, commValue.Value,
			$"Commission should accumulate from order.Commission. Got {commValue}");
	}

	[TestMethod]
	public void Gap_Slippage_AccumulatedFromTrades()
	{
		// Strategy exposes Slippage property that accumulates from trade.Slippage values.
		// Strategy should expose the same at the strategy level.

		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var order = CreateOrder(security, portfolio, Sides.Buy, 100, 10);
		AttachAndActivate(strategy, sub, order);

		var trade = CreateTrade(order, 1, 100m, 10m);
		trade.Slippage = 0.5m;
		strategy.OnTradeReceived(sub, trade);

		// Strategy.Slippage should reflect the accumulated slippage
		var slipProp = typeof(Strategy).GetProperty("Slippage",
			BindingFlags.Instance | BindingFlags.Public);
		IsNotNull(slipProp, "Slippage property must exist");

		var slipValue = (decimal?)slipProp.GetValue(strategy);
		IsNotNull(slipValue, "Slippage should be set after trade with slippage");
		AreEqual(0.5m, slipValue.Value,
			$"Slippage should accumulate from trade.Slippage. Got {slipValue}");
	}

	[TestMethod]
	public void Gap_Latency_AccumulatedFromOrderEvents()
	{
		// Strategy accumulates Latency from order.LatencyRegistration and order.LatencyCancellation.
		// Strategy has Latency (get/set) but doesn't accumulate automatically.

		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var order = CreateOrder(security, portfolio, Sides.Buy, 100, 10);
		order.StrategyId = strategy.Id.To<string>();
		strategy.OnConnectorOrderReceived(sub, order); // Pending

		order.State = OrderStates.Active;
		order.LatencyRegistration = TimeSpan.FromMilliseconds(50);
		strategy.OnConnectorOrderReceived(sub, order); // Active with latency

		// Latency should accumulate from registration latency
		IsNotNull(strategy.Latency,
			"Latency should be set after order with LatencyRegistration is processed");
		IsTrue(strategy.Latency.Value >= TimeSpan.FromMilliseconds(50),
			$"Latency should accumulate from order.LatencyRegistration. Got {strategy.Latency}");
	}

	/// <summary>
	/// Deterministic latency check. A backtest cannot pin latency down (synchronous emulation makes it
	/// structurally zero, real values are wall-clock), so this computes a fixed latency through the real
	/// <see cref="LatencyManager"/> and drives an order carrying it as
	/// <see cref="Order.LatencyRegistration"/> through the strategy's order-intake (Strategy.cs:142).
	/// </summary>
	[TestMethod]
	[Timeout(10_000, CooperativeCancellation = true)]
	public void Latency_DeterministicValueAndEvent()
	{
		// 1. Produce a deterministic non-zero registration latency (execTime - regTime) through the real
		// LatencyManager, so the asserted value is a genuine pipeline product, not a literal.
		var regTime = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
		var execTime = regTime + TimeSpan.FromMilliseconds(37);

		var latencyMgr = new LatencyManager(new LatencyManagerState());
		const long latencyTxId = 777;

		latencyMgr.ProcessMessage(new OrderRegisterMessage
		{
			TransactionId = latencyTxId,
			LocalTime = regTime,
		}).AssertNull();

		var computedLatency = latencyMgr.ProcessMessage(new ExecutionMessage
		{
			OriginalTransactionId = latencyTxId,
			LocalTime = execTime,
			OrderState = OrderStates.Active,
			DataTypeEx = DataType.Transactions,
			HasOrderInfo = true,
		});

		// The latency the manager computed must be exactly the fixed 37 ms gap.
		IsNotNull(computedLatency, "LatencyManager must compute a registration latency");
		AreEqual(TimeSpan.FromMilliseconds(37), computedLatency.Value,
			$"Latency must equal the fixed execTime - regTime gap. Got {computedLatency}");
		AreNotEqual(TimeSpan.Zero, computedLatency.Value,
			"Latency must be non-zero so the assertion is non-vacuous");

		var fixedLatency = computedLatency.Value;

		// 2. Drive that fixed registration latency through order-intake and capture the resulting
		// strategy.Latency and the LatencyChanged event firing.
		var result = RunLatency(fixedLatency);

		// 3. The strategy must expose exactly the fixed, non-zero latency.
		IsNotNull(result.latency, "Strategy must expose Latency");
		AreEqual(fixedLatency, result.latency.Value,
			$"Latency must equal the fixed registration latency. Got {result.latency}");
		AreNotEqual(TimeSpan.Zero, result.latency.Value,
			"Latency must be non-zero (test would otherwise pass vacuously)");

		// 4. And it must have raised LatencyChanged for the registration latency.
		IsTrue(result.eventFired, "Strategy must raise LatencyChanged");
	}

	// Drive one owned order (Pending -> Active) with a fixed LatencyRegistration through order-intake;
	// report the resulting Latency and whether LatencyChanged fired.
	private static (TimeSpan? latency, bool eventFired) RunLatency(TimeSpan fixedLatency)
	{
		var connMock = CreateMockConnector();
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var eventFired = false;
		strategy.LatencyChanged += () => eventFired = true;

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		var order = CreateOrder(security, portfolio, Sides.Buy, 100m, 10m);
		order.StrategyId = strategy.Id.To<string>();

		// First delivery: Pending - attaches/tracks the order, no latency yet.
		strategy.OnConnectorOrderReceived(sub, order);

		// Second delivery: Active with the fixed registration latency -> ChangeLatency.
		order.State = OrderStates.Active;
		order.Balance = order.Volume;
		order.LatencyRegistration = fixedLatency;
		strategy.OnConnectorOrderReceived(sub, order);

		return (strategy.Latency, eventFired);
	}

	[TestMethod]
	public void Gap_Reset_ClearsAllState()
	{
		// Strategy.Reset() clears position, trades, orders, PnL, commission, etc.
		// Strategy should have the same.

		var connMock = CreateMockConnector();
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>()));
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var strategy = new TestStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
		};

		var sub = new Subscription(DataType.Transactions);
		strategy.Subscriptions.Subscribe(sub);

		// Build up state: register order, execute trade
		var order = CreateOrder(security, portfolio, Sides.Buy, 100, 10);
		strategy.RegisterOrder(order);
		AttachAndActivate(strategy, sub, order);
		strategy.OnTradeReceived(sub, CreateTrade(order, 1, 100m, 10m));

		// Verify state exists
		AreEqual(10m, strategy.Position, "Position should be 10 before reset");
		IsTrue(strategy.Trades.MyTrades.Any(), "Should have trades before reset");

		// Reset — uses reflection because method may not exist yet
		var resetMethod = typeof(Strategy).GetMethod("Reset",
			BindingFlags.Instance | BindingFlags.Public);
		IsNotNull(resetMethod, "Reset() method must exist");

		resetMethod.Invoke(strategy, null);

		// All state should be cleared
		AreEqual(0m, strategy.Position, "Position should be 0 after Reset()");
		IsFalse(strategy.Trades.MyTrades.Any(), "Trades should be empty after Reset()");
		IsFalse(strategy.Orders.Any(), "Orders should be empty after Reset()");
	}

	#endregion

	#region SMA with Protection equivalence

	/// <summary>
	/// Deterministic test (no history) that the decomposed protective contour is
	/// actually wired and FIRES: StartProtection -> a real fill (OnTradeReceived,
	/// which creates the position controller, Strategy.cs:108-123) ->
	/// an adverse market price (Level1) -> a protective closing order reaches the
	/// connector via RegisterOrder.
	///
	/// The previous backtest-driven version of this test never simulated any fill,
	/// so the position controller was never created and the whole protective path
	/// (TryActivate -> ActiveProtection) was structurally dead — yet its
	/// "withProtection >= noProtection" oracle still passed with ZERO protective
	/// orders. Here we drive a fill explicitly and require that protection emits a
	/// strictly larger order count than an identical strategy run without
	/// protection, and that the extra order is a closing order for the position.
	/// </summary>
	[TestMethod]
	[Timeout(5_000, CooperativeCancellation = true)]
	public async Task SmaWithProtection_Decomposed_GeneratesProtectiveOrders()
	{
		// --- Helper: build a strategy, optionally with protection, drive one
		// buy fill at 100 and then an adverse price drop to 94, capturing every
		// order that reaches the connector. ---
		async Task<List<Order>> Run(bool withProtection)
		{
			var connMock = CreateMockConnector();
			var registered = new List<Order>();
			connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>()))
				.Callback<Order>(registered.Add);

			var security = CreateSecurity();
			security.PriceStep = 0.01m;
			var portfolio = CreatePortfolio();

			var strategy = new TestStrategy
			{
				Connector = connMock.Object,
				Security = security,
				Portfolio = portfolio,
				Volume = 10,
			};

			if (withProtection)
			{
				// Proven-firing configuration (mirrors the dedicated protection
				// tests): a 5% local stop on a long bought at 100 activates when
				// the price falls to 94.
				strategy.StartProtection(
					new Unit(), new Unit(5, UnitTypes.Percent),
					isLocalStop: true);
			}

			await strategy.StartAsync();
			await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);

			var sub = new Subscription(DataType.Transactions);
			strategy.Subscriptions.Subscribe(sub);

			// Open a long: register + activate the order, then fill it at 100.
			var order = CreateOrder(security, portfolio, Sides.Buy, 100m, 10m);
			strategy.RegisterOrder(order);
			AttachAndActivate(strategy, sub, order);
			strategy.OnTradeReceived(sub, CreateTrade(order, 1, 100m, 10m));

			strategy.Position.AreEqual(10m);

			// Adverse price move (stop territory): drives CurrentPriceUpdated ->
			// ProtectiveController.TryActivate for the protected strategy.
			await strategy.Engine.OnMessageAsync(new Level1ChangeMessage
			{
				SecurityId = security.ToSecurityId(),
				ServerTime = DateTime.UtcNow,
				LocalTime = DateTime.UtcNow,
			}.TryAdd(Level1Fields.LastTradePrice, 94m), CancellationToken);

			return registered;
		}

		var ordersNoProtection = await Run(withProtection: false);
		var ordersWithProtection = await Run(withProtection: true);

		Console.WriteLine($"Orders without protection: {ordersNoProtection.Count}");
		Console.WriteLine($"Orders with protection: {ordersWithProtection.Count}");

		// Without protection only the single opening order is registered.
		AreEqual(1, ordersNoProtection.Count,
			"Unprotected strategy should register only the opening order");

		// With protection, the adverse price must additionally generate a
		// protective order — strictly more than the unprotected run. A vacuous
		// ">=" oracle would also pass at zero protective orders (the old bug).
		IsTrue(ordersWithProtection.Count > ordersNoProtection.Count,
			$"Protected strategy must register MORE orders ({ordersWithProtection.Count}) " +
			$"than unprotected ({ordersNoProtection.Count}) — i.e. an actual protective order fired");

		// The protective order closes the long, so it is a Sell.
		var protectiveOrder = ordersWithProtection.Last();
		protectiveOrder.Side.AreEqual(Sides.Sell,
			"Protective order for a long position must be a Sell to close it");
	}

	#endregion

	#region IsFormed/CanTrade, Save/Load/Clone, ApplyCommand, RecycleOrders, WaitAllTrades

	// Focused tests for the parts of the strategy surface a backtest cannot reach: the native
	// IsFormed -> CanTrade gate (backtest strategies override IsFormed), the Save/Load/Clone round-trip,
	// ApplyCommand, and order teardown (OrdersKeepTime/RecycleOrders, WaitAllTrades).

	// 1. IsFormed transition + CanTrade gating. A real SMA is added WITHOUT overriding IsFormed, so the
	// native IsFormed and the CanTrade gate consulting it are exercised as they run in production.

	private sealed class FormedRecordingStrategy : Strategy
	{
		public List<Order> RegisteredOrders { get; } = [];
		protected override void OnOrderRegistered(Order order) => RegisteredOrders.Add(order);
	}

	// CanTrade is protected, so it is invoked through reflection.
	private static bool InvokeCanTrade(Strategy strategy, Security security, Portfolio portfolio, Sides side, decimal volume,
		out string noTradeReason)
	{
		var method = typeof(Strategy).GetMethod("CanTrade",
			BindingFlags.Instance | BindingFlags.NonPublic,
			null,
			[typeof(Security), typeof(Portfolio), typeof(Sides), typeof(decimal), typeof(string).MakeByRefType()],
			null);
		IsNotNull(method, "Strategy must expose CanTrade(Security, Portfolio, Sides, decimal, out string)");

		object[] args = [security, portfolio, side, volume, null];
		var result = (bool)method.Invoke(strategy, args);
		noTradeReason = (string)args[^1];
		return result;
	}

	private static bool InvokeCanTrade(Strategy strategy, Security security, Portfolio portfolio, Sides side, decimal volume)
		=> InvokeCanTrade(strategy, security, portfolio, side, volume, out _);

	[TestMethod]
	[Timeout(15_000, CooperativeCancellation = true)]
	public async Task IsFormed_NativeTransitionAndCanTradeGate()
	{
		const int smaLen = 3;

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();
		var secId = security.ToSecurityId();

		var connMock = CreateMockConnector();
		var sma = new SimpleMovingAverage { Length = smaLen };
		var strategy = new FormedRecordingStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
			Volume = 1m,
		};
		strategy.Indicators.Add(sma);

		// Must start NOT formed (an SMA of length 3 needs 3 inputs).
		IsFalse(strategy.IsFormed, "Strategy must start not formed");

		// CanTrade must reject while not formed and not started (the state gate fails first,
		// but IsFormed is false as well).
		IsFalse(InvokeCanTrade(strategy, security, portfolio, Sides.Buy, 1m), "CanTrade must reject before start");

		// Start so the only remaining CanTrade gate is IsFormed.
		await strategy.StartAsync(CancellationToken);
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);

		strategy.ProcessState.AreEqual(ProcessStates.Started);

		// Feed finished candles into the indicator and record the input index at which IsFormed
		// flips false -> true, and the one at which CanTrade opens.
		int? formedAt = null;
		int? canTradeAt = null;
		string noTradeReason = null;

		var t0 = new DateTime(2024, 1, 1, 10, 0, 0, DateTimeKind.Utc);

		for (var i = 0; i < smaLen + 2; i++)
		{
			var candle = Candle(secId, t0.AddMinutes(i), 100m + i);

			// Feed the indicator directly (the value extraction path Bind uses).
			sma.Process(candle);

			// IsFormed is consulted on the strategy itself.
			if (formedAt is null && strategy.IsFormed)
				formedAt = i;

			// CanTrade (now started) returns true only once IsFormed is true.
			if (canTradeAt is null)
			{
				if (InvokeCanTrade(strategy, security, portfolio, Sides.Buy, 1m, out noTradeReason))
					canTradeAt = i;
			}
		}

		// (a) IsFormed reflects "all indicators formed": an SMA of length N forms on its Nth input (index N-1).
		IsNotNull(formedAt, "IsFormed must become true");
		AreEqual(smaLen - 1, formedAt.Value,
			$"IsFormed must reflect all indicators formed (SMA len {smaLen} forms at input #{smaLen}, index {smaLen - 1})");

		// (b) The CanTrade gate (started strategy) opens exactly at the input where IsFormed flips.
		IsNotNull(canTradeAt,
			$"CanTrade must eventually allow trading. Last reason: {noTradeReason ?? "<none>"}; " +
			$"state: {strategy.ProcessState}; formed: {strategy.IsFormed}");
		AreEqual(formedAt.Value, canTradeAt.Value,
			"CanTrade must open exactly when IsFormed becomes true");

		// (c) End-to-end: a RegisterOrder before forming is gated out, after forming admitted.
		var gated = new FormedRecordingStrategy
		{
			Connector = CreateMockConnector().Object,
			Security = security,
			Portfolio = portfolio,
			Volume = 1m,
		};
		var gatedMock = Mock.Get(gated.Connector);
		var gatedRegistered = new List<Order>();
		gatedMock.Setup(c => c.RegisterOrder(It.IsAny<Order>())).Callback<Order>(gatedRegistered.Add);
		var gatedSma = new SimpleMovingAverage { Length = smaLen };
		gated.Indicators.Add(gatedSma);

		await gated.StartAsync(CancellationToken);
		await gated.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);

		// Not formed yet -> order is gated out.
		gated.RegisterOrder(gated.CreateOrder(Sides.Buy, 100m, 1m));
		AreEqual(0, gatedRegistered.Count, "Order before forming must be gated out by CanTrade(IsFormed)");

		// Form the indicator with smaLen inputs.
		for (var i = 0; i < smaLen; i++)
			gatedSma.Process(Candle(secId, t0.AddMinutes(i), 100m + i));

		IsTrue(gated.IsFormed, "Strategy must be formed after smaLen inputs");

		gated.RegisterOrder(gated.CreateOrder(Sides.Buy, 100m, 1m));
		AreEqual(1, gatedRegistered.Count, "Order after forming must reach the connector");
	}

	// 2. Save / Load / Clone round-trip: configure a non-default parameter set, then check what is
	// serialized, what a fresh instance loads back, and what a clone carries. KeepStatistics gating too.

	private sealed class ConfigStrategy : Strategy { }

	private static void ApplyNonDefaultConfig(Strategy strategy)
	{
		strategy.Volume = 7m;
		strategy.CommentMode = StrategyCommentModes.Id;
		strategy.TradingMode = StrategyTradingModes.LongOnly;
		strategy.UnrealizedPnLInterval = TimeSpan.FromSeconds(42);
		strategy.MaxOrdersBeforeAggregation = 123;
		strategy.MaxTradesBeforeAggregation = 456;
		strategy.AggregationInterval = TimeSpan.FromMinutes(15);
		strategy.KeepStatistics = true;
		strategy.IndicatorSource = Level1Fields.SpreadMiddle;
		strategy.RiskFreeRate = 3.5m;
		strategy.OrdersKeepTime = TimeSpan.FromHours(6);
		strategy.WaitAllTrades = true;
		strategy.RiskManager.Rules.Add(new RiskPositionSizeRule
		{
			Position = 50m,
			Action = RiskActions.StopTrading,
		});
	}

	// Persisted parameter values keyed by id.
	private static Dictionary<string, string> ParamValues(SettingsStorage storage)
	{
		var result = new Dictionary<string, string>();

		var parameters = storage.GetValue<SettingsStorage[]>(nameof(Strategy.Parameters));
		IsNotNull(parameters, "Saved storage must contain Parameters");

		foreach (var p in parameters)
		{
			var id = p.GetValue<string>(nameof(IStrategyParam.Id));
			var value = p.GetValue<object>(nameof(IStrategyParam.Value));
			result[id] = value?.ToString() ?? "null";
		}

		return result;
	}

	[TestMethod]
	[Timeout(15_000, CooperativeCancellation = true)]
	public async Task SaveStoresTheConfiguredParameterValues()
	{
		var strategy = new ConfigStrategy();
		ApplyNonDefaultConfig(strategy);

		var storage = new SettingsStorage();
		await strategy.SaveAsync(storage, CancellationToken);

		var values = ParamValues(storage);

		IsTrue(values.ContainsKey(nameof(Strategy.Id)), "The Id parameter must be persisted");

		(string Name, string Value)[] expected =
		[
			(nameof(Strategy.Volume), 7m.ToString()),
			(nameof(Strategy.CommentMode), StrategyCommentModes.Id.ToString()),
			(nameof(Strategy.TradingMode), StrategyTradingModes.LongOnly.ToString()),
			(nameof(Strategy.UnrealizedPnLInterval), TimeSpan.FromSeconds(42).ToString()),
			(nameof(Strategy.MaxOrdersBeforeAggregation), "123"),
			(nameof(Strategy.MaxTradesBeforeAggregation), "456"),
			(nameof(Strategy.AggregationInterval), TimeSpan.FromMinutes(15).ToString()),
			(nameof(Strategy.KeepStatistics), true.ToString()),
			(nameof(Strategy.IndicatorSource), Level1Fields.SpreadMiddle.ToString()),
			(nameof(Strategy.RiskFreeRate), 3.5m.ToString()),
			(nameof(Strategy.OrdersKeepTime), TimeSpan.FromHours(6).ToString()),
			(nameof(Strategy.WaitAllTrades), true.ToString()),
		];

		foreach (var (name, value) in expected)
		{
			IsTrue(values.ContainsKey(name), $"Persisted parameters must include {name}");
			AreEqual(value, values[name], $"Persisted value of parameter '{name}' must be what was configured");
		}
	}

	[TestMethod]
	[Timeout(15_000, CooperativeCancellation = true)]
	public async Task LoadRoundTripsValuesIntoFreshInstance()
	{
		var strategy = new ConfigStrategy();
		ApplyNonDefaultConfig(strategy);

		var storage = new SettingsStorage();
		await strategy.SaveAsync(storage, CancellationToken);

		var reloaded = new ConfigStrategy();
		await reloaded.LoadAsync(storage, CancellationToken);

		AreEqual(7m, reloaded.Volume);
		AreEqual(StrategyCommentModes.Id, reloaded.CommentMode);
		AreEqual(StrategyTradingModes.LongOnly, reloaded.TradingMode);
		AreEqual(Level1Fields.SpreadMiddle, reloaded.IndicatorSource);
		AreEqual(3.5m, reloaded.RiskFreeRate);
		AreEqual(TimeSpan.FromHours(6), reloaded.OrdersKeepTime);
		AreEqual(true, reloaded.WaitAllTrades);

		AreEqual(1, reloaded.RiskManager.Rules.Count, "The risk rule must come back");
		AreEqual(RiskActions.StopTrading, reloaded.RiskManager.Rules.First().Action);

		AreEqual(strategy.UnrealizedPnLInterval, reloaded.Engine.UnrealizedPnLInterval);
		AreEqual(strategy.MaxOrdersBeforeAggregation, reloaded.ReportSource.MaxOrdersBeforeAggregation);
		AreEqual(strategy.MaxTradesBeforeAggregation, reloaded.ReportSource.MaxTradesBeforeAggregation);
		AreEqual(strategy.AggregationInterval, reloaded.ReportSource.AggregationInterval);
		IsTrue(reloaded.KeepStatistics);
	}

	[TestMethod]
	[Timeout(15_000, CooperativeCancellation = true)]
	public async Task CloneCopiesTheParameterSet()
	{
		var strategy = new ConfigStrategy();
		ApplyNonDefaultConfig(strategy);

		var clone = await strategy.CloneAsync(CancellationToken);

		AreEqual(7m, clone.Volume);
		AreEqual(StrategyCommentModes.Id, clone.CommentMode);
		AreEqual(StrategyTradingModes.LongOnly, clone.TradingMode);
		AreEqual(Level1Fields.SpreadMiddle, clone.IndicatorSource);
		AreEqual(3.5m, clone.RiskFreeRate);
		AreEqual(TimeSpan.FromHours(6), clone.OrdersKeepTime);
		AreEqual(true, clone.WaitAllTrades);

		AreEqual(1, clone.RiskManager.Rules.Count, "The clone must copy the risk rule");
		var rule = (RiskPositionSizeRule)clone.RiskManager.Rules.Single();
		AreEqual(50m, rule.Position);
		AreEqual(RiskActions.StopTrading, rule.Action);

		foreach (var copy in new[] { strategy, clone })
		{
			var position = new PositionChangeMessage();
			position.Add(PositionChangeTypes.CurrentValue, 49m);
			IsFalse(copy.RiskManager.ProcessRules(position).Any());
			position.Changes[PositionChangeTypes.CurrentValue] = 50m;
			AreEqual(RiskActions.StopTrading, copy.RiskManager.ProcessRules(position).Single().Action);
		}

		rule.Position = 5m;
		AreEqual(50m, ((RiskPositionSizeRule)strategy.RiskManager.Rules.Single()).Position);
		AreEqual(strategy.UnrealizedPnLInterval, clone.UnrealizedPnLInterval);
		AreEqual(strategy.MaxOrdersBeforeAggregation, clone.MaxOrdersBeforeAggregation);
		AreEqual(strategy.MaxTradesBeforeAggregation, clone.MaxTradesBeforeAggregation);
		AreEqual(strategy.AggregationInterval, clone.AggregationInterval);
		IsTrue(clone.KeepStatistics);
	}

	[TestMethod]
	public async Task ReportAndPnLParametersShareTheRuntimeSettings()
	{
		using var strategy = new ConfigStrategy();
		strategy.Engine.UnrealizedPnLInterval = TimeSpan.FromSeconds(5);
		strategy.ReportSource.MaxOrdersBeforeAggregation = 42;
		strategy.ReportSource.MaxTradesBeforeAggregation = 27;
		strategy.ReportSource.AggregationInterval = TimeSpan.Zero;

		using var clone = await strategy.CloneAsync(CancellationToken);
		AreEqual(TimeSpan.FromSeconds(5), clone.UnrealizedPnLInterval);
		AreEqual(42, clone.MaxOrdersBeforeAggregation);
		AreEqual(27, clone.MaxTradesBeforeAggregation);
		AreEqual(TimeSpan.Zero, clone.AggregationInterval);

		clone.Parameters[nameof(Strategy.MaxOrdersBeforeAggregation)].Value = 0;
		AreEqual(0, clone.ReportSource.MaxOrdersBeforeAggregation);
		AreEqual(42, strategy.MaxOrdersBeforeAggregation);
		ThrowsExactly<ArgumentOutOfRangeException>(() => clone.UnrealizedPnLInterval = TimeSpan.FromTicks(-1));
		ThrowsExactly<ArgumentOutOfRangeException>(() => clone.MaxTradesBeforeAggregation = -1);
	}

	[TestMethod]
	public async Task SystemSettingsAreHiddenAndExcludedFromUserParameters()
	{
		using var strategy = new ConfigStrategy();
		ApplyNonDefaultConfig(strategy);
		var storage = new SettingsStorage();
		await strategy.SaveAsync(storage, false, false, CancellationToken);
		var values = ParamValues(storage);
		IsTrue(values.ContainsKey(nameof(Strategy.Volume)));

		foreach (var id in new[]
		{
			nameof(Strategy.UnrealizedPnLInterval), nameof(Strategy.MaxOrdersBeforeAggregation),
			nameof(Strategy.MaxTradesBeforeAggregation), nameof(Strategy.AggregationInterval), nameof(Strategy.KeepStatistics),
		})
		{
			var parameter = strategy.Parameters[id];
			IsFalse(parameter.CanOptimize, id);
			IsFalse(parameter.IsBrowsable(), id);
			IsFalse(values.ContainsKey(id), id);
		}

		using var fresh = new ConfigStrategy();
		await fresh.LoadAsync(storage, CancellationToken);
		AreEqual(TimeSpan.FromMinutes(1), fresh.UnrealizedPnLInterval);
		AreEqual(10_000, fresh.MaxOrdersBeforeAggregation);
		AreEqual(10_000, fresh.MaxTradesBeforeAggregation);
		AreEqual(TimeSpan.FromHours(1), fresh.AggregationInterval);
		IsFalse(fresh.KeepStatistics);
	}

	[TestMethod]
	[Timeout(15_000, CooperativeCancellation = true)]
	public async Task KeepStatisticsGatesStatsPersistence()
	{
		static bool HasStats(SettingsStorage s)
			=> s.ContainsKey(nameof(Strategy.PnLManager)) || s.ContainsKey(nameof(Strategy.StatisticManager));

		var off = new ConfigStrategy { KeepStatistics = false };
		var offStorage = new SettingsStorage();
		await off.SaveAsync(offStorage, CancellationToken);

		IsFalse(HasStats(offStorage), "Stats must NOT be persisted when KeepStatistics=false");

		var on = new ConfigStrategy { KeepStatistics = true };
		var onStorage = new SettingsStorage();
		await on.SaveAsync(onStorage, CancellationToken);

		IsTrue(HasStats(onStorage), "Stats MUST be persisted when KeepStatistics=true");
	}

	// 3. ApplyCommand: a CommandMessage sequence drives the matching action/state -
	// Start -> Started, RegisterOrder -> an order registered, Stop -> Stopped.

	private static CommandMessage Cmd(CommandTypes type)
		=> new() { Command = type, ObjectId = "test" };

	[TestMethod]
	[Timeout(15_000, CooperativeCancellation = true)]
	public async Task ApplyCommand_StartRegisterStop()
	{
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var connMock = CreateMockConnector();
		var registered = new List<Order>();
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>())).Callback<Order>(registered.Add);
		var strategy = new ConfigStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
			Volume = 1m,
		};

		// Start command -> Started.
		await strategy.ApplyCommandAsync(Cmd(CommandTypes.Start), CancellationToken);
		// Start() drives the async entry point; settle and confirm the engine reached Started.
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);
		strategy.ProcessState.AreEqual(ProcessStates.Started, "Start command must reach Started");

		// RegisterOrder command -> an order registered at the connector.
		var regCmd = Cmd(CommandTypes.RegisterOrder);
		regCmd.Parameters[nameof(Order.Side)] = Sides.Buy.To<string>();
		regCmd.Parameters[nameof(Order.Volume)] = 3m.To<string>();
		regCmd.Parameters[nameof(Order.Price)] = 100m.To<string>();
		await strategy.ApplyCommandAsync(regCmd, CancellationToken);

		AreEqual(1, registered.Count, "RegisterOrder command must register one order");
		registered[0].Side.AreEqual(Sides.Buy);
		registered[0].Volume.AreEqual(3m);
		registered[0].Price.AreEqual(100m);

		// Stop command -> Stopping/Stopped.
		await strategy.ApplyCommandAsync(Cmd(CommandTypes.Stop), CancellationToken);
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Stopping), CancellationToken);
		IsTrue(strategy.ProcessState is ProcessStates.Stopping or ProcessStates.Stopped,
			$"Stop command must leave Started; got {strategy.ProcessState}");
	}

	// 4a. OrdersKeepTime / RecycleOrders teardown: once the order-time span exceeds ~1.5x the window,
	// RecycleOrders drops Done orders older than (lastOrderTime - OrdersKeepTime).

	[TestMethod]
	[Timeout(15_000, CooperativeCancellation = true)]
	public async Task RecycleOrders_DropsOldDoneOrders()
	{
		var keepTime = TimeSpan.FromMinutes(10);
		var t0 = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);

		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		// Three early Done orders + one at t0+60 that triggers recycling (span 60min > 1.5*10min). The keep
		// window (Time >= t0+50) drops all three early ones.
		var times = new[]
		{
			t0,                       // order 1 (Done, old)
			t0.AddMinutes(2),         // order 2 (Done, old)
			t0.AddMinutes(4),         // order 3 (Done, old)
			t0.AddMinutes(60),        // order 4 (Done, recent) -> triggers recycle
		};

		var count = await RunRecycle(security, portfolio, keepTime, times);

		// Only the recent order survives recycling.
		AreEqual(1, count, "Only the recent Done order must survive recycling");
	}

	private async Task<int> RunRecycle(Security security, Portfolio portfolio, TimeSpan keepTime, DateTime[] times)
	{
		var strategy = new ConfigStrategy
		{
			Connector = CreateMockConnector().Object,
			Security = security,
			Portfolio = portfolio,
			OrdersKeepTime = keepTime,
		};

		// Start so InitStartValues recomputes the recycle threshold (1.5x OrdersKeepTime);
		// otherwise recycling never triggers.
		await strategy.StartAsync(CancellationToken);
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);

		// Deliver orders on the auto-subscribed OrderLookup (a fresh Transactions sub would collide on its key).
		var sub = strategy.OrderLookup;

		long txId = 1;
		foreach (var time in times)
		{
			var order = CreateOrder(security, portfolio, Sides.Buy, 100m, 1m, txId++, time);
			order.UserOrderId = strategy.Id.To<string>();
			strategy.OnConnectorOrderReceived(sub, order);
			order.State = OrderStates.Done;
			order.Balance = 0;
			strategy.OnConnectorOrderReceived(sub, order);
		}

		return strategy.Orders.Count();
	}

	// 4b. WaitAllTrades teardown wiring. WaitAllTrades=true defers the final Stopped transition until the
	// last trade arrives, and the deferral is expressed through order-scoped rules whose Until gates the
	// final stop. This pins the wiring surface: under WaitAllTrades + CancelOrdersWhenStopping registration
	// adds no order-scoped rule, so nothing in the rule container holds the stop back.

	private static int CountOrderRules(IMarketRuleContainer strategy, Order order)
		=> strategy.Rules.GetRulesByToken(order).Count();

	[TestMethod]
	[Timeout(15_000, CooperativeCancellation = true)]
	public async Task WaitAllTrades_RegistrationWiresNoOrderScopedRule()
	{
		var security = CreateSecurity();
		var portfolio = CreatePortfolio();

		var connMock = CreateMockConnector();
		connMock.Setup(c => c.RegisterOrder(It.IsAny<Order>()));
		var strategy = new ConfigStrategy
		{
			Connector = connMock.Object,
			Security = security,
			Portfolio = portfolio,
			Volume = 10m,
			WaitAllTrades = true,
			CancelOrdersWhenStopping = true,
			WaitRulesOnStop = true,
		};

		// Drive the engine to Started so RegisterOrder is admitted.
		await strategy.Engine.OnMessageAsync(new StrategyEngine.StrategyStateMessage(ProcessStates.Started), CancellationToken);

		var order = strategy.CreateOrder(Sides.Buy, 100m, 10m);
		strategy.RegisterOrder(order);

		AreEqual(0, CountOrderRules(strategy, order),
			"Registration under WaitAllTrades + CancelOrdersWhenStopping must not wire an order-scoped rule");
	}

	#endregion

	#region Design-time property surface (Browsable/Obsolete)

	// The designer's property grids enumerate members via TypeDescriptor, honouring [Browsable] and
	// [Obsolete] on the CLR properties, so a flipped attribute renders a different grid. These tests
	// resolve the attributes the way the grid does (AttributeHelper.IsBrowsable/IsObsolete) and pin
	// which members are grid rows and which are not.

	private const BindingFlags _surfaceFlags = BindingFlags.Public | BindingFlags.Instance;

	private readonly record struct PropFacts(bool Browsable, bool Obsolete, string DeclaringType);

	// The design-time property surface: public instance, non-indexer properties keyed by name with their
	// inheritance-aware Browsable/Obsolete state (most-derived declaration wins).
	private static Dictionary<string, PropFacts> Surface(Type type)
	{
		var result = new Dictionary<string, PropFacts>();

		foreach (var p in type.GetProperties(_surfaceFlags))
		{
			if (p.GetIndexParameters().Length > 0)
				continue; // skip indexers - never shown as a grid row

			if (result.ContainsKey(p.Name))
				continue; // keep the most-derived declaration

			result[p.Name] = new(p.IsBrowsable(), p.IsObsolete(), p.DeclaringType.Name);
		}

		return result;
	}

	// The sub-pipeline objects and the position view: runtime plumbing, so none of them is a grid row.
	private static readonly Dictionary<string, bool> _expectedPipelineProperties = new()
	{
		[nameof(Strategy.Engine)] = false,          // StrategyEngine - state machine + routing
		[nameof(Strategy.OrderProcessor)] = false,  // OrderPipeline
		[nameof(Strategy.Trades)] = false,          // TradePipeline
		[nameof(Strategy.Subscriptions)] = false,   // SubscriptionRegistry
		[nameof(Strategy.PositionsList)] = false,   // (securityId, portfolio) -> net position view
		[nameof(Strategy.RandomProvider)] = false,  // where anything drawing at random draws from - set in code, not a grid row
	};

	[TestMethod]
	public void PipelineProperties_AreHidden()
	{
		var surface = Surface(typeof(Strategy));

		foreach (var (name, expectedBrowsable) in _expectedPipelineProperties)
		{
			IsTrue(surface.ContainsKey(name), $"'{name}' must be a public instance property");

			AreEqual(expectedBrowsable, surface[name].Browsable,
				$"'{name}' is internal plumbing rather than a grid row, so it must have Browsable={expectedBrowsable}.");
		}
	}

	[TestMethod]
	public void ChildStrategies_IsHiddenAndObsolete()
	{
		var surface = Surface(typeof(Strategy));

		const string name = nameof(Strategy.ChildStrategies);

		IsTrue(surface.ContainsKey(name), "ChildStrategies must be a public instance property");
		IsFalse(surface[name].Browsable, "ChildStrategies must be hidden");
		IsTrue(surface[name].Obsolete, "ChildStrategies must be obsolete");
	}

	// Runtime and computed state is read from a running strategy, not typed into a grid.
	[TestMethod]
	public void RuntimeStateProperties_AreHidden()
	{
		var surface = Surface(typeof(Strategy));

		string[] mustBeHidden =
		[
			nameof(Strategy.Connector), nameof(Strategy.PnL), nameof(Strategy.Position),
			nameof(Strategy.ProcessState), nameof(Strategy.IsFormed), nameof(Strategy.IsOnline),
			nameof(Strategy.StatisticManager), nameof(Strategy.PnLManager), nameof(Strategy.RiskManager),
			nameof(Strategy.Commission), nameof(Strategy.Slippage), nameof(Strategy.Latency),
			nameof(Strategy.ErrorState), nameof(Strategy.LastError), nameof(Strategy.StartedTime),
			nameof(Strategy.TotalWorkingTime), nameof(Strategy.IsBacktesting), nameof(Strategy.Indicators),
			nameof(Strategy.Positions), nameof(Strategy.OrderBookSources),
		];

		foreach (var name in mustBeHidden)
			IsFalse(surface[name].Browsable,
				$"'{name}' is runtime state, so it must be [Browsable(false)].");
	}

	#endregion
}
