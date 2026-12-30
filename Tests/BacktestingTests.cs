namespace StockSharp.Tests;

using StockSharp.Algo.Basket;
using StockSharp.Algo.Candles;
using StockSharp.Algo.Candles.Compression;
using StockSharp.Algo.Commissions;
using StockSharp.Algo.Indicators;
using StockSharp.Algo.Strategies;
using StockSharp.Algo.Testing;
using StockSharp.Designer;
using StockSharp.Localization;

/// <summary>
/// Tests for backtesting functionality using <see cref="HistoryEmulationConnector"/> with <see cref="SmaStrategy"/>.
/// </summary>
[TestClass]
public class BacktestingTests : BaseTestClass
{
	// The whole month replayed by SmaStrategy(80/30) on 1m candles. A group of tests below used to run
	// this bit-for-bit identical backtest each on its own, differing only in which event stream they
	// collected, so it is replayed once here and every one of them asserts against the recording.
	// Started AND awaited in ClassInit so that no single test's [Timeout] has to absorb the replay.
	private static Task<FullMonthRun> _fullMonthRun;

	/// <summary>
	/// Replays the shared full-month backtest once for the whole class.
	/// </summary>
	/// <param name="context"><see cref="TestContext"/> of the class initialization.</param>
	[ClassInitialize]
	public static async Task ClassInit(TestContext context)
	{
		// Same condition as SkipIfNoHistoryData: without the sample history there is nothing to replay,
		// and every dependent test bails out on its own guard.
		if (AsmInit.SampleHistoryUnavailableReason is not null)
			return;

		var run = RunSharedFullMonthAsync(context.CancellationToken);
		_fullMonthRun = run;

		try
		{
			await run;
		}
		catch
		{
			// Swallowed on purpose: throwing from ClassInit would fail every test of this class,
			// including the many that never touch the shared run. The faulted task rethrows the very
			// same exception (original stack preserved) in the tests that await it.
		}
	}

	/// <summary>
	/// Releases the connector kept alive for the shared full-month backtest.
	/// </summary>
	[ClassCleanup]
	public static void ClassCleanup()
	{
		if (_fullMonthRun is { IsCompletedSuccessfully: true } run)
			run.Result.Dispose();

		_fullMonthRun = null;
	}

	/// <summary>
	/// Every backtest in this class replays one fixed month of real market data that ships as the
	/// StockSharp.Samples.HistoryData package. A machine that never restored it can say nothing about
	/// the backtester, so it has to be told that - and told it as a result that is neither red nor
	/// green, because a silent return counts the run as coverage it never had. When the package is
	/// there, the month it declares has to be the month it actually holds: a partially restored copy
	/// shortens every replay below without a word, and a backtest over three days answering a question
	/// asked about thirty-one is a wrong answer that looks like a passing test.
	/// </summary>
	[TestMethod]
	public async Task MissingSampleHistoryIsReportedAsInconclusiveNotAsAPass()
	{
		if (SkipIfNoHistoryData()) return;

		var storage = GetHistoryStorage()
			.GetTimeFrameCandleMessageStorage(CreateTestSecurity().Id.ToSecurityId(), TimeSpan.FromMinutes(1));

		var stored = new List<DateTime>();

		await foreach (var date in storage.GetDatesAsync().WithCancellation(CancellationToken))
			stored.Add(date.Date);

		var declared = new List<DateTime>();

		for (var date = Paths.HistoryBeginDate.Date; date <= Paths.HistoryEndDate.Date; date = date.AddDays(1))
			declared.Add(date);

		AreEquivalent(declared, stored, $"The sample history at '{Paths.HistoryDataPath}' does not hold one minute candle day per day of the window every backtest below replays ({Paths.HistoryBeginDate:yyyy-MM-dd}..{Paths.HistoryEndDate:yyyy-MM-dd}) for {Paths.HistoryDefaultSecurity}.");
	}

	private static Task<FullMonthRun> GetFullMonthRunAsync()
		=> _fullMonthRun ?? throw new InvalidOperationException("The shared full-month backtest was not started.");

	// Runs the month exactly once and records every stream the tests that share it observe.
	private static async Task<FullMonthRun> RunSharedFullMonthAsync(CancellationToken cancellationToken)
	{
		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryEndDate;

		var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		try
		{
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

			var run = new FullMonthRun(connector, strategy);

			var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			connector.StateChanged2 += state =>
			{
				if (state == ChannelStates.Stopped)
					tcs.TrySetResult(true);
			};

			// Start strategy before emulation (like BaseOptimizer.StartIteration)
			strategy.WaitRulesOnStop = false;
			strategy.Reset();
			await strategy.StartAsync(cancellationToken);

			run.SubscriptionsAfterStrategyStart = [.. connector.Subscriptions.Select(s => $"  - {s.SubscriptionMessage.Type}: {s.DataType}")];

			connector.Connect();

			run.SubscriptionsAfterConnect = [.. connector.Subscriptions.Select(s => $"  - {s.SubscriptionMessage.Type}: {s.DataType}, State: {s.State}")];

			// No sleep between Connect and Start. The fixed Task.Delay(500) that used to sit here only
			// existed so that a debug print of ConnectionState had something to show; every other
			// backtest in this file starts the emulation straight after Connect, and the run is only
			// treated as complete once the connector reports ChannelStates.Stopped, which cannot happen
			// without the connection having been established.
			await connector.StartAsync(cancellationToken);

			var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(2), cancellationToken));

			if (completed != tcs.Task)
			{
				connector.Disconnect();
				Fail("Backtest did not complete in time");
			}

			run.FinalSubscriptionCount = connector.Subscriptions.Count();
			await strategy.StopAsync(cancellationToken);
			run.Complete();

			return run;
		}
		catch
		{
			connector.Dispose();
			throw;
		}
	}

	/// <summary>
	/// Recording of the shared full-month backtest: every stream the tests assert on, captured at
	/// event time. Order/trade/PnL/position values are snapshotted rather than stored by reference
	/// because the underlying entities keep mutating while the replay runs.
	/// </summary>
	private sealed class FullMonthRun : IDisposable
	{
		/// <summary>
		/// Snapshot of one OrderReceived notification.
		/// </summary>
		public readonly record struct OrderEvent(long TransactionId, OrderStates State, DateTime Time);

		/// <summary>
		/// Snapshot of one PnLReceived2 notification.
		/// </summary>
		public readonly record struct PnLEvent(DateTime Time, decimal Realized, decimal? Unrealized, decimal? Commission);

		private readonly Lock _sync = new();

		private readonly List<OrderEvent> _orderEvents = [];
		private readonly List<string> _orderRegistrations = [];
		private readonly List<DateTime> _ownTradeTimes = [];
		private readonly List<PnLEvent> _pnlEvents = [];
		private readonly List<decimal> _positionValues = [];
		private readonly List<int> _progressValues = [];
		private readonly List<DateTime> _finishedCandleTimes = [];
		private readonly List<string> _subscriptionResponses = [];
		private readonly List<string> _connectionStates = [];
		private readonly List<string> _strategyErrors = [];

		// The replay is over once the completion source fires, but the connector's output pump can still
		// deliver a trailing notification (a Disconnected, a final State change) into these lists while
		// Complete() is copying them - which would throw and fail every dependent test at once.
		private void Record<T>(List<T> list, T value)
		{
			using (_sync.EnterScope())
				list.Add(value);
		}

		private int _connectorCandles;
		private int _strategyCandles;
		private int _strategyFinishedCandles;

		public FullMonthRun(HistoryEmulationConnector connector, SmaStrategy strategy)
		{
			Connector = connector ?? throw new ArgumentNullException(nameof(connector));
			Strategy = strategy ?? throw new ArgumentNullException(nameof(strategy));

			// Counters keep the Interlocked form they had; every list append goes through Record so it
			// cannot race with the Complete() snapshot.
			connector.CandleReceived += (sub, candle) =>
			{
				Interlocked.Increment(ref _connectorCandles);

				if (candle.State == CandleStates.Finished)
					Record(_finishedCandleTimes, candle.OpenTime);
			};

			connector.SubscriptionReceived += (sub, resp) => Record(_subscriptionResponses, $"OK {sub.DataType}");
			connector.SubscriptionFailed += (sub, error, isSubscribe) => Record(_subscriptionResponses, $"FAILED {sub.DataType}: {error.Message}");

			connector.Connected += () => Record(_connectionStates, "Connected");
			connector.Disconnected += () => Record(_connectionStates, "Disconnected");
			connector.ConnectionError += ex => Record(_connectionStates, $"Error: {ex.Message}");
			connector.StateChanged2 += state => Record(_connectionStates, $"State: {state}");

			connector.ProgressChanged += progress => Record(_progressValues, progress);

			strategy.OrderReceived += (sub, order) =>
			{
				// ServerTime is set by the emulator on each state change, Time only once at
				// registration; both the time and the state must be taken now because the Order entity
				// is reused and keeps changing.
				Record(_orderEvents, new OrderEvent(order.TransactionId, order.State, order.ServerTime != default ? order.ServerTime : order.Time));
			};

			strategy.OrderRegistering += order => Record(_orderRegistrations, $"Registering order: {order.Side} {order.Volume} @ {order.Price}");

			strategy.OwnTradeReceived += (sub, trade) => Record(_ownTradeTimes, trade.Trade.ServerTime);

			strategy.PnLReceived2 += (s, pf, time, realized, unrealized, commission) => Record(_pnlEvents, new PnLEvent(time, realized, unrealized, commission));

			// Position entities are reused and re-valued, so the value is taken at event time.
			strategy.PositionReceived += (s, pos) => Record(_positionValues, pos.CurrentValue ?? 0);

			strategy.CandleReceived += (sub, candle) =>
			{
				Interlocked.Increment(ref _strategyCandles);

				if (candle.State == CandleStates.Finished)
					Interlocked.Increment(ref _strategyFinishedCandles);
			};

			strategy.Error += (strat, ex) => Record(_strategyErrors, ex.Message);
		}

		public HistoryEmulationConnector Connector { get; }
		public SmaStrategy Strategy { get; }

		public int ConnectorCandles => _connectorCandles;
		public int StrategyCandles => _strategyCandles;
		public int StrategyFinishedCandles => _strategyFinishedCandles;

		public string[] SubscriptionsAfterStrategyStart { get; set; }
		public string[] SubscriptionsAfterConnect { get; set; }
		public int FinalSubscriptionCount { get; set; }

		public IReadOnlyList<OrderEvent> OrderEvents { get; private set; } = [];
		public IReadOnlyList<string> OrderRegistrations { get; private set; } = [];
		public IReadOnlyList<DateTime> OwnTradeTimes { get; private set; } = [];
		public IReadOnlyList<PnLEvent> PnLEvents { get; private set; } = [];
		public IReadOnlyList<decimal> PositionValues { get; private set; } = [];
		public IReadOnlyList<int> ProgressValues { get; private set; } = [];
		public IReadOnlyList<DateTime> FinishedCandleOpenTimes { get; private set; } = [];
		public IReadOnlyList<string> SubscriptionResponses { get; private set; } = [];
		public IReadOnlyList<string> ConnectionStates { get; private set; } = [];
		public IReadOnlyList<string> StrategyErrors { get; private set; } = [];

		/// <summary>
		/// Freezes every recorded stream into an immutable snapshot once the replay is over. The tests
		/// share this single instance and run in parallel, so none of them may observe a list that is
		/// still being appended to (a trailing Disconnected notification, for instance) nor alter what
		/// the others read.
		/// </summary>
		public void Complete()
		{
			using var _ = _sync.EnterScope();

			OrderEvents = [.. _orderEvents];
			OrderRegistrations = [.. _orderRegistrations];
			OwnTradeTimes = [.. _ownTradeTimes];
			PnLEvents = [.. _pnlEvents];
			PositionValues = [.. _positionValues];
			ProgressValues = [.. _progressValues];
			FinishedCandleOpenTimes = [.. _finishedCandleTimes];
			SubscriptionResponses = [.. _subscriptionResponses];
			ConnectionStates = [.. _connectionStates];
			StrategyErrors = [.. _strategyErrors];
		}

		public void Dispose() => Connector.Dispose();
	}

	/// <summary>
	/// Simple test to verify backtest completes without hanging and orders work.
	/// Uses short time period to run fast.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task BacktestCompletesWithoutHanging()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		// Use only 2 days of data for fast test
		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryBeginDate.AddDays(2);

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		var ordersReceived = 0;
		var execMessagesWithIds = 0;
		var execMessagesWithoutIds = 0;

		connector.OrderReceived += (sub, order) =>
		{
			Interlocked.Increment(ref ordersReceived);
		};

		// Track ExecutionMessages at different levels
		var execAtEmulationTotal = 0;
		var execAtEmulationWithIds = 0;
		var execAtBasket = 0;

		// Track at EmulationMessageAdapter output
		connector.EmulationAdapter.NewOutMessageAsync += (msg, ct) =>
		{
			if (msg is ExecutionMessage exec && exec.HasOrderInfo)
			{
				Interlocked.Increment(ref execAtEmulationTotal);
				var ids = exec.GetSubscriptionIds();
				if (ids.Length > 0)
					Interlocked.Increment(ref execAtEmulationWithIds);
			}
			return default;
		};

		// Track at BasketMessageAdapter output
		connector.Adapter.NewOutMessageAsync += (msg, ct) =>
		{
			if (msg is ExecutionMessage exec && exec.HasOrderInfo)
			{
				var ids = exec.GetSubscriptionIds();
				if (ids.Length > 0)
					Interlocked.Increment(ref execMessagesWithIds);
				else
					Interlocked.Increment(ref execMessagesWithoutIds);
				Interlocked.Increment(ref execAtBasket);
			}
			return default;
		};

		var tcs = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				tcs.TrySetResult(true);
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

		strategy.WaitRulesOnStop = false;
		strategy.Reset();
		await strategy.StartAsync(CancellationToken);

		connector.Connect();
		await connector.StartAsync(CancellationToken);

		// Short timeout - should complete quickly with 2 days of data
		var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(15), CancellationToken));

		if (completed != tcs.Task)
		{
			connector.Disconnect();
			Fail("Backtest did not complete in 15 seconds");
		}

		IsTrue(connector.IsFinished, "Backtest should finish");
		Console.WriteLine($"OrdersReceived: {ordersReceived}");
		Console.WriteLine($"ExecMsgs at Emulation: {execAtEmulationTotal} total, {execAtEmulationWithIds} with IDs");
		Console.WriteLine($"ExecMsgs at Basket: {execAtBasket} (with IDs: {execMessagesWithIds}, without IDs: {execMessagesWithoutIds})");
		Console.WriteLine($"Strategy Orders: {strategy.Orders.Count()}");
		Console.WriteLine($"Strategy MyTrades: {strategy.MyTrades.Count()}");

		// Check order states
		var states = strategy.Orders.GroupBy(o => o.State).Select(g => $"{g.Key}:{g.Count()}");
		Console.WriteLine($"Order states: {states.JoinCommaSpace()}");

		// The instrumentation above exists to catch the regression where order-info execution
		// messages reach the basket output WITHOUT subscription IDs (they then cannot be routed to
		// strategy/connector subscribers). Assert that integrity instead of merely printing it:
		// every order-info execution that reaches the basket must carry subscription IDs.
		AreEqual(0, execMessagesWithoutIds,
			$"Order-info execution messages must carry subscription IDs at the basket output (without IDs={execMessagesWithoutIds}, with IDs={execMessagesWithIds})");

		// When the strategy actually placed orders, those orders must produce order-info execution
		// messages all the way through the emulator and basket layers (no exec loss).
		if (ordersReceived > 0)
		{
			IsTrue(execAtEmulationTotal > 0, $"Orders were placed ({ordersReceived}) but no order execs reached the emulation adapter");
			IsTrue(execAtBasket > 0, $"Orders were placed ({ordersReceived}) but no order execs reached the basket adapter");
			IsTrue(execMessagesWithIds > 0, "Order-info execution messages at the basket must carry subscription IDs when orders were placed");
		}
	}

	/// <summary>
	/// A run over a storage with none of the history its strategy asks for: the candle subscription is refused, no market
	/// data is left to replay, and the run ends by itself instead of waiting for data forever.
	/// </summary>
	[TestMethod]
	public async Task ARunWhoseOnlyMarketDataIsRefusedEndsByItself()
	{
		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = Helper.MemorySystem.GetStorage(Helper.MemorySystem.GetSubTemp());

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryBeginDate.AddDays(2);

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		var stopped = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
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

		strategy.WaitRulesOnStop = false;
		strategy.Reset();
		await strategy.StartAsync(CancellationToken);

		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(15), CancellationToken));

		if (completed != stopped.Task)
			connector.Disconnect();

		IsTrue(completed == stopped.Task, "The run is still waiting for history the storage does not hold.");
	}

	/// <summary>
	/// A run that ended because none of its market data exists did not go the whole way: it says why with an error, it
	/// is not finished, and its progress does not reach the end - so no host shows it as a completed backtest.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task ARunWithNoneOfItsMarketDataEndsWithAnError()
	{
		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();
		var storageRegistry = Helper.MemorySystem.GetStorage(Helper.MemorySystem.GetSubTemp());

		await using var connector = CreateConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			Paths.HistoryBeginDate,
			Paths.HistoryBeginDate.AddDays(2));

		var (completed, errors, progress) = await RunToTheEndAsync(connector, async () =>
		{
			var strategy = new BarCountingStrategy
			{
				Connector = connector,
				Security = security,
				Portfolio = portfolio,
				TimeFrame = TimeSpan.FromMinutes(1),
				WaitRulesOnStop = false,
			};

			strategy.Reset();
			await strategy.StartAsync(CancellationToken);
			connector.Connect();
			await connector.StartAsync(CancellationToken);
		});

		IsTrue(completed, "The run is still waiting for history the storage does not hold.");
		IsFalse(connector.IsFinished, "A run without any of its market data is reported as finished.");
		IsTrue(errors.Length > 0, "The run ended without saying why.");
		IsFalse(progress.Contains(100), "The run reported full progress.");
	}

	/// <summary>
	/// A run told to stop on a failed subscription stops on the refused candles and says why: it is not finished, the
	/// connector reports the failed subscription, and the progress does not claim the whole way.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task ARunStoppedOnARefusedSubscriptionEndsWithAnError()
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var start = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
		var fs = Helper.MemorySystem;

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			fs.GetStorage(fs.GetSubTemp()),
			start,
			start.AddDays(2));

		connector.StopOnSubscriptionError = true;

		var (completed, errors, progress) = await RunToTheEndAsync(connector, async () =>
		{
			var strategy = new BarCountingStrategy
			{
				Connector = connector,
				Security = security,
				Portfolio = portfolio,
				TimeFrame = TimeSpan.FromMinutes(1),
				WaitRulesOnStop = false,
			};

			strategy.Reset();
			await strategy.StartAsync(CancellationToken);
			connector.Connect();
			await connector.StartAsync(CancellationToken);
		});

		IsTrue(completed, "The run did not stop on the refused subscription.");
		IsFalse(connector.IsFinished, "A run stopped on a refused subscription is reported as finished.");
		IsTrue(errors.Length > 0, "The run ended without saying why.");
		IsFalse(progress.Contains(100), "The run reported full progress.");
	}

	/// <summary>
	/// A run without its market data keeps the error it ended on, so a host that looks at the run once it has stopped can
	/// tell why: it is the error the connector reported, and it says the market data is missing. The strategy starts before
	/// the connection, as the Designer starts it, or after it, as the Shell does.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	[DataRow(false)]
	[DataRow(true)]
	public async Task ARunWithoutItsMarketDataKeepsTheErrorItEndedOn(bool connectsFirst)
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var start = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
		var fs = Helper.MemorySystem;

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			fs.GetStorage(fs.GetSubTemp()),
			start,
			start.AddDays(2));

		var strategy = new BarCountingStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			TimeFrame = TimeSpan.FromMinutes(1),
			WaitRulesOnStop = false,
		};

		var (completed, errors, _) = await RunToTheEndAsync(connector, async () =>
		{
			strategy.Reset();

			if (connectsFirst)
			{
				connector.Connect();
				await strategy.StartAsync(CancellationToken);
			}
			else
			{
				await strategy.StartAsync(CancellationToken);
				connector.Connect();
			}

			await connector.StartAsync(CancellationToken);
		});

		IsTrue(completed, "The run is still waiting for history the storage does not hold.");
		IsNotNull(connector.StopError, "The run does not keep the error it ended on.");
		AreEqual(LocalizedStrings.NoData, connector.StopError.Message);
		IsTrue(errors.Contains(connector.StopError), "The error the run ended on is not the one it reported.");
	}

	/// <summary>
	/// A strategy executed over a run that asks for no market data is stopped with the error that says so, and its
	/// execution reports the error instead of a run that completed.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task ExecutingAStrategyThatAsksForNoMarketDataReportsTheError()
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var start = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
		var fs = Helper.MemorySystem;

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			fs.GetStorage(fs.GetSubTemp()),
			start,
			start.AddDays(1));

		var strategy = new NoMarketDataStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			WaitRulesOnStop = false,
		};

		strategy.Reset();

		var (completed, error) = await strategy.ExecAsync(async cancellationToken =>
		{
			connector.Connect();
			await connector.StartAsync(cancellationToken);
		}, CancellationToken);

		IsFalse(completed, "A strategy that asked for no market data is reported as having completed its run.");
		AreEqual(LocalizedStrings.NoData, error?.Message, "The execution does not say the strategy had no market data.");
	}

	/// <summary>
	/// The same for a strategy executed over a run that is already going, as a host does that starts the run first, when all
	/// the market data it asks for is refused for want of history: its execution reports the error instead of waiting for
	/// data the run does not hold.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task ExecutingAStrategyWhoseMarketDataIsRefusedOverAGoingRunReportsTheError()
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var start = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
		var fs = Helper.MemorySystem;

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			fs.GetStorage(fs.GetSubTemp()),
			start,
			start.AddDays(2));

		var strategy = new BarCountingStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			TimeFrame = TimeSpan.FromMinutes(5),
			WaitRulesOnStop = false,
		};

		strategy.Reset();

		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var execution = strategy.ExecAsync(_ => default, CancellationToken).AsTask();

		IsTrue(await Task.WhenAny(execution, Task.Delay(TimeSpan.FromSeconds(15), CancellationToken)) == execution,
			"The execution is still waiting for history the storage does not hold.");

		var (completed, error) = await execution;

		IsFalse(completed, "A strategy whose market data was all refused is reported as having completed its run.");
		AreEqual(LocalizedStrings.NoData, error?.Message, "The execution does not say the strategy had no market data.");
	}

	// Starts without asking for any market data.
	private sealed class NoMarketDataStrategy : Strategy
	{
	}

	/// <summary>
	/// A strategy that subscribes to market data as it starts is left running; one that subscribes to none is stopped with
	/// the error that says it has no market data.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task OnlyAStrategyWithoutMarketDataIsStoppedForIt()
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var start = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
		var fs = Helper.MemorySystem;

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			fs.GetStorage(fs.GetSubTemp()),
			start,
			start.AddDays(1));

		var idle = new NoMarketDataStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			WaitRulesOnStop = false,
		};

		var trading = new BarCountingStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			TimeFrame = TimeSpan.FromMinutes(1),
			WaitRulesOnStop = false,
		};

		idle.Reset();
		trading.Reset();

		await idle.StartAsync(CancellationToken);
		await trading.StartAsync(CancellationToken);

		IsTrue(await idle.StopIfNoMarketDataAsync(CancellationToken), "A strategy without market data was left running.");
		IsFalse(await trading.StopIfNoMarketDataAsync(CancellationToken), "A strategy with market data was stopped.");

		AreEqual(ProcessStates.Stopped, idle.ProcessState);
		AreEqual(LocalizedStrings.NoData, idle.LastError?.Message);
		AreEqual(ProcessStates.Started, trading.ProcessState);

		await trading.StopAsync(CancellationToken);
	}

	// Starts a run the given way and waits for it to stop, collecting the errors it raised and the progress it reported.
	private async Task<(bool Completed, Exception[] Errors, int[] Progress)> RunToTheEndAsync(HistoryEmulationConnector connector, Func<Task> start)
	{
		var sync = new Lock();
		var errors = new List<Exception>();
		var progress = new List<int>();
		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.Error += error =>
		{
			using (sync.EnterScope())
				errors.Add(error);
		};

		connector.ProgressChanged += step =>
		{
			using (sync.EnterScope())
				progress.Add(step);
		};

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		await start();

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(15), CancellationToken)) == stopped.Task;

		if (!completed)
			connector.Disconnect();

		using (sync.EnterScope())
			return (completed, [.. errors], [.. progress]);
	}

	/// <summary>
	/// Verify that candles are built from ticks during backtest (BuildFrom = Ticks).
	/// Reproduces the WPF sample scenario where ticks are the data source.
	/// </summary>
	[TestMethod]
	public async Task BacktestBuildCandlesFromTicks()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryBeginDate.AddDays(2);

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		var candleCount = 0;

		var tcs = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				tcs.TrySetResult(true);
		};

		connector.Connect();

		// subscribe to candles built from ticks
		var subscription = new Subscription(
			TimeSpan.FromMinutes(1).TimeFrame(),
			security)
		{
			MarketData =
			{
				BuildFrom = DataType.Ticks,
				BuildMode = MarketDataBuildModes.Build,
				IsFinishedOnly = true,
			}
		};

		connector.CandleReceived += (sub, candle) =>
		{
			Interlocked.Increment(ref candleCount);
		};

		connector.Subscribe(subscription);

		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(30), CancellationToken));

		if (completed != tcs.Task)
		{
			connector.Disconnect();
			Fail("Backtest did not complete in 30 seconds");
		}

		IsTrue(candleCount > 0, $"Should build candles from ticks, got {candleCount}");
	}

	/// <summary>
	/// Verify that candles are built from Level1 during backtest (BuildFrom = Level1).
	/// </summary>
	[TestMethod]
	public async Task BacktestBuildCandlesFromLevel1()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryBeginDate.AddDays(2);

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		var candleCount = 0;

		var tcs = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				tcs.TrySetResult(true);
		};

		connector.Connect();

		var subscription = new Subscription(
			TimeSpan.FromMinutes(1).TimeFrame(),
			security)
		{
			MarketData =
			{
				BuildFrom = DataType.Level1,
				BuildMode = MarketDataBuildModes.Build,
				BuildField = Level1Fields.BestBidPrice,
				IsFinishedOnly = true,
			}
		};

		connector.CandleReceived += (sub, candle) =>
		{
			Interlocked.Increment(ref candleCount);
		};

		connector.Subscribe(subscription);

		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(30), CancellationToken));

		if (completed != tcs.Task)
		{
			connector.Disconnect();
			Fail("Backtest did not complete in 30 seconds");
		}

		IsTrue(candleCount > 0, $"Should build candles from Level1, got {candleCount}");
	}

	/// <summary>
	/// Multi-day backtest with BuildFrom=Ticks — reproduces WPF sample scenario.
	/// Tests that backtest completes without hanging for the configured date range.
	/// Unlike <see cref="BacktestFullMonth_BuildFromTicks_WithStrategy"/> this one keeps the default
	/// <see cref="Security.PriceStep"/> and subscribes through the connector rather than through a
	/// strategy, so it covers the connector-level tick-to-candle path.
	/// </summary>
	[TestMethod]
	public async Task BacktestFullMonth_BuildFromTicks()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		// The oracle here is that the connector-level tick-to-candle replay runs to 100% progress, and
		// progress is relative to the configured range, so a week exercises it exactly as the whole
		// month did - just without re-reading three more weeks of ticks. Still well beyond the two days
		// of BacktestBuildCandlesFromTicks, so the multi-day progress stepping stays covered.
		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryBeginDate.AddDays(7);

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		var candleCount = 0;
		var lastProgress = 0;

		connector.ProgressChanged += step =>
		{
			if (step % 10 == 0 && step > lastProgress)
				Console.WriteLine($"Progress: {step}%, candles: {candleCount}");
			lastProgress = step;
		};

		var tcs = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				tcs.TrySetResult(true);
		};

		connector.Connect();

		// Subscribe to candles built from ticks (same as WPF Ticks mode)
		var subscription = new Subscription(
			TimeSpan.FromMinutes(1).TimeFrame(),
			security)
		{
			MarketData =
			{
				BuildFrom = DataType.Ticks,
				BuildMode = MarketDataBuildModes.Build,
				IsFinishedOnly = true,
			}
		};

		connector.CandleReceived += (sub, candle) =>
		{
			Interlocked.Increment(ref candleCount);
		};

		connector.Subscribe(subscription);

		await connector.StartAsync(CancellationToken);

		// generous timeout for a multi-day tick replay
		using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
		cts.Token.Register(() => tcs.TrySetResult(false));
		var ok = await tcs.Task;

		Console.WriteLine($"Final: progress={lastProgress}%, candles={candleCount}");

		IsTrue(ok, $"Backtest should complete without timeout (progress reached {lastProgress}%)");
		IsTrue(lastProgress >= 100, $"Progress should reach 100%, got {lastProgress}%");
		IsTrue(candleCount > 0, $"Should have candles, got {candleCount}");
	}

	/// <summary>
	/// Full month backtest with a strategy that really builds its candles from ticks
	/// (<see cref="WpfSmaStrategy"/> with <see cref="DataType.Ticks"/> as the build source,
	/// <see cref="MarketDataBuildModes.Build"/>). Verifies the tick-driven candle path is
	/// actually exercised end-to-end: the strategy places orders, those orders fill into
	/// trades, and no OrderRegisterFailed occurs due to the emulator time-race condition.
	/// </summary>
	[TestMethod]
	[Timeout(360_000, CooperativeCancellation = true)]
	public async Task BacktestFullMonth_BuildFromTicks_WithStrategy()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		security.PriceStep = 0.01m;
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryEndDate;

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		var lastProgress = 0;
		var orderErrors = 0;

		// Verify the candles the strategy trades on are genuinely built from ticks
		// (BuildMode=Build), not loaded from the candle storage.
		var tickBuiltCandles = 0;
		connector.CandleReceived += (sub, candle) =>
		{
			// Candle subscriptions always carry a MarketDataMessage, so MarketData is safe here.
			if (candle.State == CandleStates.Finished && sub.MarketData.BuildFrom == DataType.Ticks)
				Interlocked.Increment(ref tickBuiltCandles);
		};

		connector.ProgressChanged += step => lastProgress = step;
		connector.OrderRegisterFailReceived += (_, fail) =>
		{
			Interlocked.Increment(ref orderErrors);
			Console.WriteLine($"OrderRegisterFailed: {fail.Error.Message}");
		};

		var tcs = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				tcs.TrySetResult(true);
		};

		// Real BuildFrom=Ticks strategy: its candle subscription uses
		// BuildFrom=Ticks + BuildMode=Build (see WpfSmaStrategy.OnStarted2).
		var strategy = new WpfSmaStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			Volume = 1,
			CandleType = TimeSpan.FromMinutes(1).TimeFrame(),
			LongSma = 80,
			ShortSma = 10,
			BuildFrom = DataType.Ticks,
		};

		connector.Connect();
		await strategy.StartAsync(CancellationToken);
		await connector.StartAsync(CancellationToken);

		using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
		cts.Token.Register(() => tcs.TrySetResult(false));
		var ok = await tcs.Task;

		await strategy.StopAsync(CancellationToken);

		var orders = strategy.Orders.Count();
		var trades = strategy.MyTrades.Count();

		Console.WriteLine($"Progress: {lastProgress}%");
		Console.WriteLine($"Tick-built candles: {tickBuiltCandles}");
		Console.WriteLine($"Strategy trades: {trades}");
		Console.WriteLine($"Strategy orders: {orders}");
		Console.WriteLine($"Order errors (time race): {orderErrors}");
		Console.WriteLine($"Strategy PnL: {strategy.PnL}");

		IsTrue(ok, $"Backtest should complete without timeout (progress reached {lastProgress}%)");
		IsTrue(tickBuiltCandles > 0, $"Strategy must trade on candles built from ticks, got {tickBuiltCandles}");
		IsTrue(orders > 0, $"Tick-built SMA strategy should place orders over a full month, got {orders}");
		IsTrue(trades > 0, $"Tick-built SMA strategy orders should produce fills over a full month, got {trades}");
		AreEqual(0, orderErrors, $"No OrderRegisterFailed (time race) errors should occur, got {orderErrors}");
	}

	/// <summary>
	/// Backtest with BuildFrom=Ticks subscription and order registration.
	/// Reproduces time race: CandleBuilderMessageAdapter absorbs ticks,
	/// Connector._currentTime lags behind emulator._lastInputTime.
	/// </summary>
	[TestMethod]
	public async Task BacktestBuildFromTicks_OrderTimeMismatch()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		security.PriceStep = 0.01m;
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = startTime.AddDays(3);

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		var orderErrors = 0;
		var orderCount = 0;
		var candleCount = 0;

		connector.OrderRegisterFailReceived += (_, fail) =>
		{
			Interlocked.Increment(ref orderErrors);
			Console.WriteLine($"OrderRegisterFailed: {fail.Error.Message}");
		};

		var tcs = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				tcs.TrySetResult(true);
		};

		connector.Connect();

		// Subscribe to candles with BuildFrom=Ticks (like the console/WPF sample)
		var subscription = new Subscription(
			TimeSpan.FromMinutes(1).TimeFrame(),
			security)
		{
			MarketData =
			{
				BuildFrom = DataType.Ticks,
				BuildMode = MarketDataBuildModes.Build,
				IsFinishedOnly = true,
			}
		};

		var side = Sides.Buy;
		connector.CandleReceived += (sub, candle) =>
		{
			if (candle.State != CandleStates.Finished)
				return;

			Interlocked.Increment(ref candleCount);

			// register order on every 50th candle
			if (candleCount % 50 != 0)
				return;

			side = side == Sides.Buy ? Sides.Sell : Sides.Buy;
			var order = new Order
			{
				Security = security,
				Portfolio = portfolio,
				Side = side,
				Price = candle.ClosePrice,
				Volume = 1,
				Type = OrderTypes.Limit,
			};
			connector.RegisterOrder(order);
			Interlocked.Increment(ref orderCount);
		};

		connector.Subscribe(subscription);

		await connector.StartAsync(CancellationToken);

		using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
		cts.Token.Register(() => tcs.TrySetResult(false));
		var ok = await tcs.Task;

		Console.WriteLine($"Candles: {candleCount}, Orders: {orderCount}, Errors: {orderErrors}");

		IsTrue(ok, "Backtest should complete without timeout");
		IsTrue(orderCount > 0, $"Should have placed orders, got {orderCount}");
		AreEqual(0, orderErrors, $"No OrderRegisterFailed errors should occur (got {orderErrors} out of {orderCount} orders)");
	}

	private static Security CreateTestSecurity()
	{
		return new() { Id = Paths.HistoryDefaultSecurity };
	}

	private static Portfolio CreateTestPortfolio()
	{
		return Portfolio.CreateSimulator();
	}

	private static IStorageRegistry GetHistoryStorage()
	{
		var fs = Helper.FileSystem;
		return fs.GetStorage(Paths.HistoryDataPath);
	}

	/// <summary>
	/// What a handler of the emulator's state change throws is not lost and does not break the run:
	/// it is reported through the connector's error event, for the change that came with the start as
	/// well as for the one that comes with the disconnect. It is reported once the lock that guards the
	/// state is let go - a handler of the error is not made to run inside it.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task AnErrorOfAStateChangeHandlerIsReportedAsAConnectorError()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);

		await using var connector = CreateConnector(secProvider, pfProvider, GetHistoryStorage(), Paths.HistoryBeginDate, Paths.HistoryBeginDate.AddDays(2));

		// what each report of an error found: its text, and whether the state lock was free by then
		var reports = new SynchronizedList<(string Error, bool IsStateLockFree)>();

		connector.Error += error =>
		{
			// A state message that changes nothing still has to take the state lock, and it comes from
			// another thread here: it gets through only if the lock is not held while the error is reported.
			var state = connector.State;
			// Start the clock only once the probe is running. A busy test worker pool is not a held lock.
			using var started = new ManualResetEventSlim();
			var probe = Task.Factory.StartNew(() =>
			{
				started.Set();
				return connector.SendOutMessageAsync(new EmulationStateMessage { State = state }, CancellationToken).AsTask();
			}, CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

			started.Wait(CancellationToken);
			reports.Add((error.Message, probe.Wait(TimeSpan.FromSeconds(5), CancellationToken)));
		};

		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);

			if (state is ChannelStates.Started or ChannelStates.Stopped)
				throw new InvalidOperationException($"handler failed at {state}");
		};

		// the replay runs to its end only when something asks it for data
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

		strategy.WaitRulesOnStop = false;
		strategy.Reset();
		await strategy.StartAsync(CancellationToken);

		connector.Connect();
		await connector.StartAsync(CancellationToken);

		await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken);

		// a report is counted once its probe is over, so nothing is still being added when the list is read
		await Helper.WaitUntilAsync(() => reports.Count >= 2, TimeSpan.FromSeconds(20), CancellationToken,
			"both failures of the handler are reported");

		var seen = reports.SyncGet(r => r.ToArray());

		IsTrue(seen.Any(r => r.Error == $"handler failed at {ChannelStates.Started}"), "the failure at the start is reported");
		IsTrue(seen.Any(r => r.Error == $"handler failed at {ChannelStates.Stopped}"), "the failure at the stop is reported");
		AreEqual(ChannelStates.Stopped, connector.State);
		IsTrue(seen.All(r => r.IsStateLockFree), "an error must be reported once the state lock is let go");
	}

	// Reports a machine that never restored the sample history package as inconclusive and names it.
	// Returning quietly instead would let every backtest in this class be counted as a test that passed
	// on a machine where not one of them replayed a single candle.
	private static bool SkipIfNoHistoryData()
	{
		if (AsmInit.SampleHistoryUnavailableReason is string reason)
			Inconclusive(reason);

		return false;
	}

	private static HistoryEmulationConnector CreateConnector(
		ISecurityProvider secProvider,
		IPortfolioProvider pfProvider,
		IStorageRegistry storageRegistry,
		DateTime startTime,
		DateTime stopTime,
		bool verifyMode = true)
	{
		var connector = new HistoryEmulationConnector(secProvider, pfProvider, storageRegistry)
		{
			HistoryMessageAdapter =
			{
				StartDate = startTime,
				StopDate = stopTime,
			},
		};

		connector.EmulationAdapter.Settings.MatchOnTouch = true;
		((MarketEmulator)connector.EmulationAdapter.Emulator).VerifyMode = verifyMode;

		return connector;
	}

	/// <summary>
	/// Create a deterministic connector that processes all messages synchronously.
	/// Uses <see cref="PassThroughMessageChannel"/> instead of <see cref="InMemoryMessageChannel"/>
	/// to eliminate async background processing that causes non-determinism.
	/// </summary>
	internal static HistoryEmulationConnector CreateDeterministicConnector(
		ISecurityProvider secProvider,
		IPortfolioProvider pfProvider,
		IStorageRegistry storageRegistry,
		DateTime startTime,
		DateTime stopTime,
		bool verifyMode = true)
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

		// Use PassThroughMessageChannel for synchronous, deterministic processing.
		// InMemoryMessageChannel uses an async background task with a priority queue,
		// which causes non-deterministic ordering when strategy feedback (orders)
		// competes with market data for processing time.
		var connector = new HistoryEmulationConnector(
			historyAdapter, true,
			new PassThroughMessageChannel(),
			secProvider, pfProvider,
			storageRegistry.ExchangeInfoProvider);

		connector.EmulationAdapter.Settings.MatchOnTouch = true;
		((MarketEmulator)connector.EmulationAdapter.Emulator).VerifyMode = verifyMode;

		return connector;
	}

	private sealed class MultiTimeFrameTradingStrategy : Strategy
	{
		private readonly Lock _sync = new();
		private readonly List<(TimeSpan TimeFrame, DateTime CandleTime, CandleStates State, DateTime StrategyTime)> _observations = [];
		private bool _isDailyBullish;
		private bool _entrySubmitted;

		public (TimeSpan TimeFrame, DateTime CandleTime, CandleStates State, DateTime StrategyTime)[] Observations
		{
			get
			{
				using (_sync.EnterScope())
					return [.. _observations];
			}
		}

		public DateTime? EntrySignalTime { get; private set; }
		public DateTime? EntryStrategyTime { get; private set; }
		public Order EntryOrder { get; private set; }
		public DateTime EntryFrom { get; set; }

		protected override void OnStarted2(DateTime time)
		{
			base.OnStarted2(time);

			SubscribeCandles(TimeSpan.FromDays(1), isFinishedOnly: false)
				.Bind(candle => ProcessCandle(TimeSpan.FromDays(1), candle))
				.Start();

			SubscribeCandles(TimeSpan.FromMinutes(5), isFinishedOnly: false)
				.Bind(candle => ProcessCandle(TimeSpan.FromMinutes(5), candle))
				.Start();
		}

		private void ProcessCandle(TimeSpan timeFrame, ICandleMessage candle)
		{
			var strategyTime = CurrentTime;

			using (_sync.EnterScope())
				_observations.Add((timeFrame, candle.LocalTime, candle.State, strategyTime));

			if (timeFrame == TimeSpan.FromDays(1))
			{
				if (candle.State == CandleStates.Finished && candle.CloseTime <= EntryFrom)
					_isDailyBullish = candle.ClosePrice > candle.OpenPrice;

				return;
			}

			if (candle.State != CandleStates.Finished || candle.LocalTime < EntryFrom || !_isDailyBullish || _entrySubmitted)
				return;

			_entrySubmitted = true;
			EntrySignalTime = candle.LocalTime;
			EntryStrategyTime = strategyTime;
			EntryOrder = BuyMarket(Volume);
		}
	}

	/// <summary>
	/// Regression test for GitHub issue #680. A real strategy consumes daily and five-minute
	/// candles, uses the previous completed daily candle as a filter, and submits an order on
	/// the first eligible intraday candle. Neither candle callbacks nor the order are allowed
	/// to inherit a future time from the still-active daily candle.
	/// </summary>
	[TestMethod]
	[Timeout(30_000, CooperativeCancellation = true)]
	public async Task MultiTimeFrameStrategy_DoesNotLeakDailyFutureTimeIntoIntradayTrading()
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var secId = security.ToSecurityId();
		var dailyTimeFrame = TimeSpan.FromDays(1);
		var intradayTimeFrame = TimeSpan.FromMinutes(5);
		var previousDay = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
		var tradingDay = previousDay.AddDays(1);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		static TimeFrameCandleMessage CreateCandle(
			SecurityId securityId,
			TimeSpan timeFrame,
			DateTime openTime,
			DateTime highTime,
			DateTime lowTime,
			decimal open,
			decimal high,
			decimal low,
			decimal close,
			decimal volume)
			=> new()
			{
				SecurityId = securityId,
				TypedArg = timeFrame,
				DataType = timeFrame.TimeFrame(),
				OpenTime = openTime,
				HighTime = highTime,
				LowTime = lowTime,
				CloseTime = openTime + timeFrame,
				OpenPrice = open,
				HighPrice = high,
				LowPrice = low,
				ClosePrice = close,
				TotalVolume = volume,
				State = CandleStates.Finished,
			};

		var dailyCandles = new[]
		{
			// A legitimately completed candle provides the strategy's daily trend filter.
			CreateCandle(secId, dailyTimeFrame, previousDay,
				previousDay.AddHours(10), previousDay.AddHours(20),
				100, 110, 90, 105, 1_000),

			// Its High/Low are still in the future when the first five-minute candle completes.
			CreateCandle(secId, dailyTimeFrame, tradingDay,
				tradingDay.AddMinutes(10), tradingDay.AddMinutes(20),
				105, 115, 95, 110, 1_000),
		};

		var intradayCandles = Enumerable.Range(0, 7)
			.Select(i =>
			{
				var openTime = tradingDay.AddMinutes(i * 5);
				var open = 100m + i;

				return CreateCandle(secId, intradayTimeFrame, openTime,
					openTime.AddMinutes(2), openTime.AddMinutes(4),
					open, open + 2, open - 1, open + 1, 100);
			})
			.ToArray();

		await storageRegistry
			.GetTimeFrameCandleMessageStorage(secId, dailyTimeFrame)
			.SaveAsync(dailyCandles, CancellationToken);

		await storageRegistry
			.GetTimeFrameCandleMessageStorage(secId, intradayTimeFrame)
			.SaveAsync(intradayCandles, CancellationToken);

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);

		await using var connector = CreateDeterministicConnector(
			secProvider,
			pfProvider,
			storageRegistry,
			previousDay,
			tradingDay.AddMinutes(31));

		var strategy = new MultiTimeFrameTradingStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			Volume = 1,
			EntryFrom = tradingDay.AddMinutes(5),
			WaitRulesOnStop = false,
		};

		var errors = new List<string>();
		var errorsSync = new Lock();
		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.Error += error =>
		{
			using (errorsSync.EnterScope())
				errors.Add($"Connector: {error.Message}");
		};

		strategy.Error += (_, error) =>
		{
			using (errorsSync.EnterScope())
				errors.Add($"Strategy: {error.Message}");
		};

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		strategy.Reset();
		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(
			stopped.Task,
			Task.Delay(TimeSpan.FromSeconds(10), CancellationToken));

		if (completed != stopped.Task)
		{
			connector.Disconnect();
			Fail("Multi-timeframe backtest did not complete in time.");
		}

		var observations = strategy.Observations;
		var violations = new List<string>();

		using (errorsSync.EnterScope())
			violations.AddRange(errors);

		if (!observations.Any(o => o.TimeFrame == dailyTimeFrame))
			violations.Add("The strategy received no daily candles.");

		if (!observations.Any(o => o.TimeFrame == intradayTimeFrame))
			violations.Add("The strategy received no five-minute candles.");

		for (var i = 1; i < observations.Length; i++)
		{
			var previous = observations[i - 1];
			var current = observations[i];

			if (current.CandleTime < previous.CandleTime)
			{
				violations.Add(
					$"Candle callback time moved backwards: {previous.TimeFrame} at {previous.CandleTime:O} -> " +
					$"{current.TimeFrame} at {current.CandleTime:O}.");
			}
		}

		foreach (var observation in observations)
		{
			if (observation.StrategyTime != observation.CandleTime)
			{
				violations.Add(
					$"Strategy time {observation.StrategyTime:O} does not match " +
					$"{observation.TimeFrame} candle callback time {observation.CandleTime:O} ({observation.State}).");
			}
		}

		var expectedSignalTime = tradingDay.AddMinutes(5);

		if (strategy.EntrySignalTime is not DateTime signalTime)
		{
			violations.Add("The strategy did not produce an intraday entry signal.");
		}
		else
		{
			if (signalTime != expectedSignalTime)
				violations.Add($"Entry signal time is {signalTime:O}; expected {expectedSignalTime:O}.");

			if (strategy.EntryStrategyTime != signalTime)
			{
				violations.Add(
					$"Entry saw strategy time {strategy.EntryStrategyTime:O} for a candle at {signalTime:O}.");
			}

			if (strategy.EntryOrder is null)
			{
				violations.Add("The strategy did not submit its entry order.");
			}
			else if (strategy.EntryOrder.Time != signalTime)
			{
				violations.Add(
					$"Entry order time is {strategy.EntryOrder.Time:O}; signal candle time is {signalTime:O}.");
			}
		}

		if (!strategy.MyTrades.Any())
			violations.Add("The entry order produced no own trade.");

		IsTrue(violations.Count == 0,
			$"Multi-timeframe strategy exposed {violations.Count} time/order violation(s):\n" +
			string.Join(Environment.NewLine, violations.Take(30)));
	}

	// What one candle callback saw.
	private readonly record struct BarSighting(
		CandleStates State,
		DateTime OpenTime,
		DateTime CloseTime,
		DateTime LocalTime,
		DateTime StrategyTime);

	/// <summary>
	/// Records every candle it is shown and buys at market on the first finished bar of the run.
	/// </summary>
	private sealed class FirstBarStrategy : Strategy
	{
		private readonly Lock _sync = new();
		private readonly List<BarSighting> _sightings = [];

		public BarSighting[] Sightings
		{
			get
			{
				using (_sync.EnterScope())
					return [.. _sightings];
			}
		}

		public TimeSpan TimeFrame { get; set; }
		public Order EntryOrder { get; private set; }
		public DateTime? EntryTime { get; private set; }

		public void StopOnNextMessage() => RequestStop();

		protected override void OnStarted2(DateTime time)
		{
			base.OnStarted2(time);

			SubscribeCandles(TimeFrame, isFinishedOnly: false)
				.Bind(ProcessCandle)
				.Start();
		}

		private void ProcessCandle(ICandleMessage candle)
		{
			using (_sync.EnterScope())
				_sightings.Add(new(candle.State, candle.OpenTime, candle.CloseTime, candle.LocalTime, CurrentTime));

			if (candle.State != CandleStates.Finished || EntryOrder is not null)
				return;

			EntryTime = CurrentTime;
			EntryOrder = BuyMarket(Volume);
		}
	}

	// Six contiguous bars, each a step above the one before it, so a fill can be traced to the bar
	// whose prints it came from.
	private static TimeFrameCandleMessage[] CreateContiguousBars(SecurityId secId, DateTime start, TimeSpan timeFrame, int count)
		=> [.. Enumerable.Range(0, count).Select(i =>
		{
			var openTime = start + TimeSpan.FromTicks(timeFrame.Ticks * i);
			var open = 100m + i;

			return new TimeFrameCandleMessage
			{
				SecurityId = secId,
				TypedArg = timeFrame,
				DataType = timeFrame.TimeFrame(),
				OpenTime = openTime,
				HighTime = openTime + TimeSpan.FromTicks(timeFrame.Ticks / 5 * 2),
				LowTime = openTime + TimeSpan.FromTicks(timeFrame.Ticks / 5 * 4),
				CloseTime = openTime + timeFrame,
				OpenPrice = open,
				HighPrice = open + 2,
				LowPrice = open - 1,
				ClosePrice = open + 1,
				TotalVolume = 100,
				State = CandleStates.Finished,
			};
		})];

	/// <summary>
	/// Replays <paramref name="barCount"/> contiguous bars of stored history through the emulator and
	/// returns the strategy that watched them, having bought at market on the first finished bar.
	/// </summary>
	private async Task<FirstBarStrategy> ReplayContiguousBarsAsync(int barCount, List<string> failures)
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var secId = security.ToSecurityId();
		var timeFrame = TimeSpan.FromMinutes(5);
		var start = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		await storageRegistry
			.GetTimeFrameCandleMessageStorage(secId, timeFrame)
			.SaveAsync(CreateContiguousBars(secId, start, timeFrame, barCount), CancellationToken);

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);

		await using var connector = CreateDeterministicConnector(
			secProvider,
			pfProvider,
			storageRegistry,
			start,
			start + TimeSpan.FromTicks(timeFrame.Ticks * (barCount + 1)));

		var strategy = new FirstBarStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			Volume = 1,
			TimeFrame = timeFrame,
			WaitRulesOnStop = false,
		};

		var sync = new Lock();
		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		connector.Error += error =>
		{
			using (sync.EnterScope())
				failures.Add($"Connector: {error.Message}");
		};

		connector.OrderRegisterFailReceived += (_, fail) =>
		{
			using (sync.EnterScope())
				failures.Add($"Order {fail.Order.TransactionId} was refused: {fail.Error.Message}");
		};

		strategy.Error += (_, error) =>
		{
			using (sync.EnterScope())
				failures.Add($"Strategy: {error.Message}");
		};

		strategy.Reset();
		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(
			stopped.Task,
			Task.Delay(TimeSpan.FromSeconds(15), CancellationToken));

		if (completed != stopped.Task)
		{
			connector.Disconnect();
			Fail("The candle replay did not reach its stop date in time.");
		}

		return strategy;
	}

	/// <summary>
	/// A bar becomes known when it closes. Everything it reports - its high, its low, its close - is
	/// settled only at that moment, so a finished bar covering [T, T+1) belongs to the strategy's
	/// clock at T+1. Handing it over stamped T shows the strategy the whole of a bar at the instant
	/// that bar begins, which is knowledge of the future written into the data itself, and a live
	/// connector never does it: <see cref="StockSharp.Algo.Candles.Compression.CandleBuilder"/> marks
	/// a candle finished and stamps it with the time of the value that closed it.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task AFinishedBarReachesAStrategyStampedAtItsCloseNotAtItsOpen()
	{
		var failures = new List<string>();
		var strategy = await ReplayContiguousBarsAsync(6, failures);

		var finished = strategy.Sightings.Where(s => s.State == CandleStates.Finished).ToArray();

		// Five of the six, because the closing bar of a replay is the one whose delivery depends on the
		// run outliving it; the stamp of the rest is what this test is about.
		IsTrue(finished.Length >= 5,
			$"The replay stored six bars and the strategy saw {finished.Length} finished one(s).");

		var wrong = finished.Where(s => s.LocalTime != s.CloseTime).ToArray();

		IsTrue(wrong.Length == 0,
			$"{wrong.Length} of {finished.Length} finished bar(s) reached the strategy stamped at " +
			$"something other than their close: " +
			wrong.Take(5).Select(s => $"[{s.OpenTime:HH:mm}-{s.CloseTime:HH:mm}) arrived at {s.LocalTime:HH:mm}").JoinComma());

		var early = finished.Where(s => s.StrategyTime < s.CloseTime).ToArray();

		IsTrue(early.Length == 0,
			$"{early.Length} finished bar(s) were handed over while the strategy's clock still stood " +
			$"before their close: " +
			early.Take(5).Select(s => $"[{s.OpenTime:HH:mm}-{s.CloseTime:HH:mm}) at strategy time {s.StrategyTime:HH:mm}").JoinComma());
	}

	/// <summary>
	/// The prints a bar is made of reach the book when the bar closes, so a strategy shown that bar at
	/// its close is shown it against a book that already holds those prints. The first finished bar of
	/// a run is where this is decided: if the bar arrives before its own prints do, the market order
	/// it prompts meets an empty book and the opening bar of every candle backtest is untradeable.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task AnOrderSentOnTheFirstFinishedBarOfARunCanTrade()
	{
		var failures = new List<string>();
		var strategy = await ReplayContiguousBarsAsync(6, failures);

		IsNotNull(strategy.EntryOrder, "The strategy saw no finished bar to buy on.");

		var trades = strategy.MyTrades.ToArray();

		IsTrue(trades.Length > 0,
			$"The market order sent on the first finished bar (at {strategy.EntryTime:HH:mm}) did not trade. " +
			$"Order state is {strategy.EntryOrder.State}, balance {strategy.EntryOrder.Balance} of {strategy.EntryOrder.Volume}. " +
			(failures.Count > 0 ? string.Join("; ", failures.Take(5)) : "No failure was reported."));
	}

	[TestMethod]
	[DataRow(false, 0)]
	[DataRow(true, 0)]
	[DataRow(false, 3)]
	[DataRow(true, 3)]
	[Timeout(30_000, CooperativeCancellation = true)]
	public async Task TwoMarketsReplayOnlyTheAvailableCandleVolume(bool increaseDepth, int latencySeconds)
	{
		var btc = new Security { Id = "BTCUSDT@TEST", Board = ExchangeBoard.Test, PriceStep = 0.1m, VolumeStep = 0.001m };
		var ton = new Security { Id = "TONUSDT@TEST", Board = ExchangeBoard.Test, PriceStep = 0.0001m, VolumeStep = 0.001m };
		var portfolio = Helper.CreatePortfolio();
		var start = new DateTime(2024, 3, 1, 10, 0, 0, DateTimeKind.Utc);
		var frame = TimeSpan.FromMinutes(1);
		var fs = Helper.MemorySystem;
		var storage = fs.GetStorage(fs.GetSubTemp());
		foreach (var security in new[] { btc, ton })
		{
			var bars = CreateContiguousBars(security.ToSecurityId(), start, frame, 3);
			foreach (var bar in bars)
			{
				bar.OpenPrice = bar.HighPrice = bar.LowPrice = bar.ClosePrice = security == btc ? 62000m : 3.7724m;
				bar.TotalVolume = 0.320m;
			}
			await storage.GetTimeFrameCandleMessageStorage(security.ToSecurityId(), frame).SaveAsync(bars, CancellationToken);
		}

		await using var connector = CreateDeterministicConnector(new CollectionSecurityProvider([btc, ton]),
			new CollectionPortfolioProvider([portfolio]), storage, start, start.AddMinutes(4));
		connector.EmulationSettings.IncreaseDepthVolume = increaseDepth;
		connector.EmulationSettings.Latency = TimeSpan.FromSeconds(latencySeconds);
		connector.EmulationSettings.CommissionRules = [new CommissionTradeRule { Value = 0.01m }];
		using var strategy = new FirstBarStrategy { Connector = connector, Security = btc, Portfolio = portfolio, TimeFrame = frame, Volume = 1m };
		var fills = new List<ExecutionMessage>();
		connector.EmulationAdapter.Emulator.NewOutMessageAsync += (message, _) =>
		{
			if (message is ExecutionMessage exec && exec.DataType == DataType.Transactions && exec.HasTradeInfo())
				fills.Add(exec);
			return default;
		};
		var (completed, errors, _) = await RunToTheEndAsync(connector, async () =>
		{
			strategy.Reset();
			await strategy.StartAsync(CancellationToken);
			connector.Connect();
			connector.Subscribe(new(frame.TimeFrame(), ton));
			await connector.StartAsync(CancellationToken);
		});
		IsTrue(completed);
		AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.Message)));
		var entry = strategy.EntryOrder;
		IsNotNull(entry);
		var volume = increaseDepth ? 1m : 0.320m;
		var fill = fills.Single();
		var trade = strategy.MyTrades.Single().Trade;
		AreEqual(btc.ToSecurityId(), fill.SecurityId);
		AreEqual(start + frame + TimeSpan.FromSeconds(latencySeconds), fill.ServerTime);
		AreEqual(fill.ServerTime, trade.ServerTime);
		AreEqual(62000m, fill.TradePrice);
		AreEqual(fill.TradePrice, trade.Price);
		AreEqual(volume, fill.TradeVolume);
		AreEqual(volume, trade.Volume);
		AreEqual(volume, strategy.Position);
		AreEqual(OrderStates.Done, entry.State);
		AreEqual(1m - volume, entry.Balance);
		AreEqual(0.01m, strategy.Commission);
	}

	[TestMethod]
	[DataRow(false)]
	[DataRow(true)]
	[Timeout(45_000, CooperativeCancellation = true)]
	public async Task StopWithALiveOrderAtTheEndOfHistory(bool stopWhileConnected)
	{
		if (SkipIfNoHistoryData()) return;

		var btc = new Security { Id = Paths.HistoryDefaultSecurity, PriceStep = 0.1m, VolumeStep = 0.001m };
		var ton = new Security { Id = Paths.HistoryDefaultSecurity2, PriceStep = 0.0001m, VolumeStep = 0.1m };
		var portfolio = Helper.CreatePortfolio();
		var frame = TimeSpan.FromMinutes(1);
		var start = Paths.HistoryBeginDate;
		await using var connector = CreateDeterministicConnector(new CollectionSecurityProvider([btc, ton]),
			new CollectionPortfolioProvider([portfolio]), GetHistoryStorage(), start, start.AddMinutes(10));
		using var strategy = new FirstBarStrategy { Connector = connector, Security = btc, Portfolio = portfolio, TimeFrame = frame, Volume = 1m };
		var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var failures = new List<Exception>();
		connector.SubscriptionFailed += (_, error, _) => failures.Add(error);
		connector.OrderCancelFailReceived += (_, fail) => failures.Add(fail.Error);
		strategy.ProcessStateChanged += s =>
		{
			if (s.ProcessState == ProcessStates.Stopped)
				stopped.SetResult();
		};
		Order limit = null;
		strategy.OwnTradeReceived += (_, trade) =>
		{
			limit ??= strategy.SellLimit(Math.Ceiling(trade.Trade.Price * 1.05m), 1m);
		};
		var (completed, errors, _) = await RunToTheEndAsync(connector, async () =>
		{
			strategy.Reset();
			await strategy.StartAsync(CancellationToken);
			connector.Connect();
			connector.Subscribe(new(frame.TimeFrame(), ton));
			connector.CandleReceived += (_, candle) =>
			{
				if (stopWhileConnected && limit?.State == OrderStates.Active && strategy.ProcessState == ProcessStates.Started)
					strategy.StopOnNextMessage();
			};
			await connector.StartAsync(CancellationToken);
		});
		IsTrue(completed);
		IsNotNull(limit);
		if (!stopWhileConnected)
			await strategy.StopAsync(CancellationToken);
		await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);
		AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.Message)));
		AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures.Select(e => e.Message)));
		AreEqual(1m, strategy.Position);
		IsTrue(strategy.MyTrades.Single().Trade.Price > 0m);
		if (stopWhileConnected)
			AreEqual(OrderStates.Done, limit.State);
	}

	[TestMethod]
	[Timeout(30_000, CooperativeCancellation = true)]
	public async Task ReplayAfterAnInterruptedTradeStartsWithAFreshClock()
	{
		var start = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc);
		var frame = TimeSpan.FromMinutes(1);
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var fs = Helper.MemorySystem;
		var storage = fs.GetStorage(fs.GetSubTemp());
		await storage.GetTimeFrameCandleMessageStorage(security.ToSecurityId(), frame)
			.SaveAsync(CreateContiguousBars(security.ToSecurityId(), start, frame, 4), CancellationToken);
		await using var connector = CreateDeterministicConnector(new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]), storage, start, start.AddMinutes(10));
		var stops = 0;
		var errors = new List<Exception>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stops++;
		};
		connector.Error += errors.Add;
		connector.SubscriptionFailed += (_, error, _) => errors.Add(error);

		async Task Replay(bool interrupt, bool refuse)
		{
			connector.HistoryMessageAdapter.StopDate = start.AddMinutes(refuse ? 1 : 10);
			connector.EmulationSettings.Failing = refuse ? 100 : 0;
			using var strategy = new FirstBarStrategy { Connector = connector, Security = security, Portfolio = portfolio, TimeFrame = frame, Volume = 1m };
			var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var failures = new List<OrderFail>();
			void Disconnected() => disconnected.TrySetResult();
			connector.Disconnected += Disconnected;
			if (interrupt)
				strategy.OwnTradeReceived += (_, _) => connector.Disconnect();
			strategy.OrderRegisterFailReceived += (_, fail) =>
			{
				failures.Add(fail);
				connector.Disconnect();
			};

			await strategy.StartAsync(CancellationToken);
			connector.Connect();
			await connector.StartAsync(CancellationToken);
			await disconnected.Task.WaitAsync(CancellationToken);
			connector.Disconnected -= Disconnected;
			await strategy.StopAsync(CancellationToken);

			AreEqual(0, errors.Count, errors.FirstOrDefault()?.Message);
			AreEqual(!interrupt && !refuse, connector.IsFinished);
			AreEqual(refuse ? 1 : 0, failures.Count);
			AreEqual(refuse ? 0 : 1, strategy.MyTrades.Count());
			if (refuse)
				IsNotNull(failures.Single().Error);
			await connector.ClearCacheAsync(CancellationToken);
			AreEqual(default(DateTime), connector.EmulationAdapter.Emulator.CurrentTime);
		}

		await Replay(interrupt: true, refuse: false);
		await Replay(interrupt: false, refuse: true);
		await Replay(interrupt: false, refuse: false);
		AreEqual(3, stops);
	}

	[TestMethod]
	[DataRow(MessageTypes.Time, 0)]
	[DataRow(MessageTypes.Time, 3)]
	[DataRow(MessageTypes.Execution, 0)]
	[DataRow(MessageTypes.Execution, 3)]
	[DataRow(MessageTypes.QuoteChange, 0)]
	[DataRow(MessageTypes.QuoteChange, 3)]
	[Timeout(45_000, CooperativeCancellation = true)]
	public async Task StrategySeesTheSameCloseAcrossAGap(MessageTypes trigger, int delaySeconds)
	{
		var start = new DateTime(2026, 1, 2, 10, 1, 0, DateTimeKind.Utc);
		var close = start.AddMinutes(1);
		var jump = start.AddMinutes(4);
		var frame = TimeSpan.FromMinutes(1);

		async Task<(DateTime Candle, DateTime Order, DateTime Fill, decimal Price, decimal? Commission)> Run(params DateTime[] times)
		{
			var security = Helper.CreateSecurity(100);
			var other = Helper.CreateSecurity(200);
			var id = other.ToSecurityId();
			var portfolio = Helper.CreatePortfolio();
			var fs = Helper.MemorySystem;
			var storage = fs.GetStorage(fs.GetSubTemp());
			await storage.GetTimeFrameCandleMessageStorage(security.ToSecurityId(), frame)
				.SaveAsync(CreateContiguousBars(security.ToSecurityId(), start, frame, 1), CancellationToken);
			if (trigger == MessageTypes.QuoteChange)
			{
				await storage.GetQuoteMessageStorage(id).SaveAsync([.. times.Select(time => new QuoteChangeMessage
				{
					SecurityId = id, ServerTime = time, Bids = [new(199m, 10m)], Asks = [new(201m, 10m)],
				})], CancellationToken);
			}
			else if (times.Length > 0)
			{
				await storage.GetTickMessageStorage(id).SaveAsync([.. times.Select(time => new ExecutionMessage
				{
					DataTypeEx = DataType.Ticks, SecurityId = id, ServerTime = time, TradeId = time.Ticks,
					TradePrice = 200m, TradeVolume = 10m,
				})], CancellationToken);
			}

			await using var connector = CreateDeterministicConnector(new CollectionSecurityProvider([security, other]),
				new CollectionPortfolioProvider([portfolio]), storage, start, jump);
			connector.EmulationSettings.Latency = TimeSpan.FromSeconds(delaySeconds);
			connector.EmulationSettings.CommissionRules = [new CommissionTradeRule { Value = 0.01m }];
			using var strategy = new FirstBarStrategy { Connector = connector, Security = security, Portfolio = portfolio, TimeFrame = frame, Volume = 1m };
			var (completed, errors, _) = await RunToTheEndAsync(connector, async () =>
			{
				strategy.Reset();
				await strategy.StartAsync(CancellationToken);
				connector.Connect();
				if (times.Length > 0)
					connector.Subscribe(new(trigger == MessageTypes.QuoteChange ? DataType.MarketDepth : DataType.Ticks, other));
				await connector.StartAsync(CancellationToken);
			});
			IsTrue(completed);
			AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.Message)));
			var trade = strategy.MyTrades.Single().Trade;
			return (strategy.Sightings.Single(s => s.State == CandleStates.Finished).LocalTime,
				strategy.EntryTime.Value, trade.ServerTime, trade.Price, strategy.Commission);
		}

		// With no intermediate data the replay clock advances directly to the end of the run.
		var uninterrupted = trigger == MessageTypes.Time ? await Run(close) : await Run(close, jump);
		AreEqual(close, uninterrupted.Candle);
		AreEqual(close, uninterrupted.Order);
		AreEqual(close.AddSeconds(delaySeconds), uninterrupted.Fill);
		AreEqual(0.01m, uninterrupted.Commission);
		AreEqual(uninterrupted, trigger == MessageTypes.Time ? await Run() : await Run(jump));
		if (trigger != MessageTypes.Time)
			AreEqual(uninterrupted, await Run(close.AddTicks(1), jump));
	}

	[TestMethod]
	[Timeout(30_000, CooperativeCancellation = true)]
	public async Task StrategyReceivesIndependentStopAndFreezeUpdates()
	{
		var start = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc);
		var security = Helper.CreateSecurity(100);
		security.PriceStep = 0.00005m;
		var id = security.ToSecurityId();
		var portfolio = Helper.CreatePortfolio();
		var fs = Helper.MemorySystem;
		var storage = fs.GetStorage(fs.GetSubTemp());
		Level1ChangeMessage Quote(int second) => new Level1ChangeMessage { ServerTime = start.AddSeconds(second), SecurityId = id }
			.Add(Level1Fields.BestBidPrice, 1.2300m).Add(Level1Fields.BestAskPrice, 1.2301m);
		await storage.GetLevel1MessageStorage(id).SaveAsync([
			Quote(1).Add(Level1Fields.MinStopDistance, 0.00015m).Add(Level1Fields.FreezeDistance, 0.00005m),
			Quote(2).Add(Level1Fields.FreezeDistance, 0m),
			Quote(3).Add(Level1Fields.MinStopDistance, 0.00020m),
		], CancellationToken);
		await using var connector = CreateDeterministicConnector(new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]), storage, start, start.AddMinutes(1));
		using var strategy = new Strategy { Connector = connector, Security = security, Portfolio = portfolio };
		var updates = new List<(decimal? Stop, decimal? Freeze)>();
		var subscription = new Subscription(DataType.Level1, security);
		strategy.Level1Received += (sub, message) =>
		{
			if (sub == subscription)
				updates.Add((message.TryGetDecimal(Level1Fields.MinStopDistance), message.TryGetDecimal(Level1Fields.FreezeDistance)));
		};

		var (completed, errors, _) = await RunToTheEndAsync(connector, async () =>
		{
			await strategy.StartAsync(CancellationToken);
			connector.Connect();
			strategy.Subscribe(subscription);
			await connector.StartAsync(CancellationToken);
		});
		IsTrue(completed);
		AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(e => e.Message)));
		AreEqual(3, updates.Count);
		AreEqual(((decimal?)0.00015m, (decimal?)0.00005m), updates[0]);
		AreEqual(((decimal?)null, (decimal?)0m), updates[1]);
		AreEqual(((decimal?)0.00020m, (decimal?)null), updates[2]);
	}

	// Where a Designer template lands once it is compiled in: every file of Designer.Templates\Backtest
	// declares "namespace StockSharp.Designer", and nothing else in this assembly uses that namespace.
	private const string _templatesNamespace = "StockSharp.Designer";

	// Folder the mask in Tests.csproj reads, relative to the test output directory.
	private const string _templatesFolder = "../../../../Designer.Templates/Backtest/";

	// Templates that send no order by design, each with what it does instead. This list is the only
	// way past the order promise below, and it is asserted in both directions: a listed template that
	// starts trading fails until it is taken off the list.
	private static readonly Dictionary<string, string> _nonTradingTemplates = new(StringComparer.Ordinal)
	{
		[nameof(EmptyStrategy)] = "a blank starting point - it declares one parameter, logs on start and subscribes to nothing, so it has no signal to trade on",
	};

	/// <summary>
	/// Every strategy template the Designer.Templates mask compiles into this assembly.
	/// </summary>
	public static IEnumerable<object[]> TemplateStrategies
		=> typeof(BacktestingTests)
			.Assembly
			.GetTypes()
			.Where(t => t.Namespace == _templatesNamespace && !t.IsAbstract && typeof(Strategy).IsAssignableFrom(t))
			.OrderBy(t => t.Name)
			.Select(t => new object[] { t });

	/// <summary>
	/// The templates are compiled in by mask, and this is what makes the mask worth having: a file
	/// added to the templates folder must arrive as a type in this assembly, or it is a template
	/// nobody tests. One type per file, named after the file, is the rule the templates follow.
	/// </summary>
	[TestMethod]
	public void EveryTemplateFileIsCompiledIn()
	{
		var onDisk = Directory
			.GetFiles(_templatesFolder, "*.cs")
			.Select(Path.GetFileNameWithoutExtension)
			.ToArray();

		IsTrue(onDisk.Length > 0, $"no template source found under {Path.GetFullPath(_templatesFolder)}");

		var compiled = typeof(BacktestingTests)
			.Assembly
			.GetTypes()
			.Where(t => t.Namespace == _templatesNamespace)
			.Select(t => t.Name)
			.ToHashSet(StringComparer.Ordinal);

		var missing = onDisk.Where(name => !compiled.Contains(name)).ToArray();

		IsTrue(missing.Length == 0,
			$"{missing.Length} template file(s) never reached the test assembly: {string.Join(", ", missing)}. " +
			$"The mask in Tests.csproj is what pulls them in, so a template it misses is compiled nowhere and tested by nothing.");
	}

	/// <summary>
	/// A template's parameters are a promise: each instrument it declares is one a user fills in,
	/// saves and optimizes over, so each one has to reach the market. A template that names two and
	/// trades one quietly runs a single-instrument strategy under a pair strategy's name - which is
	/// exactly what <see cref="PairStrategy"/> did. Every template the mask pulls in is replayed here
	/// and held to its own declaration, so the next one is covered the day it is added.
	/// </summary>
	/// <param name="templateType">Strategy template to replay.</param>
	[TestMethod]
	[DynamicData(nameof(TemplateStrategies))]
	[Timeout(120_000, CooperativeCancellation = true)]
	public async Task TemplateStrategyTradesEveryDeclaredSecurity(Type templateType)
	{
		const int candleCount = 60;
		const int allowedLength = 8;

		var strategy = templateType.CreateInstance<Strategy>();

		// Only the parameters the template adds are read as a statement about what it trades; the ones
		// Strategy brings with it (OrdersKeepTime, HistorySize and the rest) say nothing about that.
		var ownParams = GetTemplateParams(strategy);

		// A template ships production indicator lengths - 80 and 30 in the SMA family - and an average
		// that long never forms inside the replayed window. They are scaled down together, so a
		// fast/slow pair stays a fast/slow pair.
		var lengths = ownParams.Where(p => p.Type == typeof(int) && p.Value is int and > 0).ToArray();

		if (lengths.Length > 0)
		{
			var longest = lengths.Max(p => (int)p.Value);

			foreach (var param in lengths)
				param.Value = Math.Max(2, (int)Math.Round((int)param.Value * (double)allowedLength / longest));
		}

		// An instrument a template trades is an instrument it declares as a parameter of its own; a
		// template that declares none trades Strategy.Security, the one instrument every strategy has.
		var declared = new List<Security>();

		foreach (var param in ownParams.Where(p => p.Type == typeof(Security)))
		{
			var leg = Helper.CreateSecurity(100);
			param.Value = leg;
			declared.Add(leg);
		}

		if (declared.Count == 0)
			declared.Add(Helper.CreateSecurity(100));

		// An order sent without naming an instrument goes to Strategy.Security.
		strategy.Security = declared[0];

		// Which series to lay down is read off the template too: a candle DataType or a plain TimeSpan
		// parameter is a timeframe it will subscribe to.
		var timeFrames = new HashSet<TimeSpan>();

		foreach (var param in ownParams)
		{
			if (param.Type == typeof(DataType) && param.Value is DataType dt && dt.IsTFCandles)
				timeFrames.Add(dt.GetTimeFrame());
			else if (param.Type == typeof(TimeSpan) && param.Value is TimeSpan tf && tf > TimeSpan.Zero)
				timeFrames.Add(tf);
		}

		if (timeFrames.Count == 0)
			timeFrames.Add(TimeSpan.FromMinutes(1));

		var portfolio = Helper.CreatePortfolio();
		var start = new DateTime(2026, 1, 5, 10, 0, 0, DateTimeKind.Utc);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		// Every declared instrument is priced through the whole window on every timeframe the template
		// asks for, so the only thing that can keep an order away from one of them is the template.
		foreach (var leg in declared)
		{
			var secId = leg.ToSecurityId();

			foreach (var timeFrame in timeFrames)
			{
				await storageRegistry
					.GetTimeFrameCandleMessageStorage(secId, timeFrame)
					.SaveAsync(BuildTriangleWave(secId, timeFrame, start, candleCount), CancellationToken);
			}
		}

		var window = timeFrames.Max();

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider(declared),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			start,
			start + TimeSpan.FromTicks(window.Ticks * (candleCount + 1)));

		strategy.Connector = connector;
		strategy.Portfolio = portfolio;
		strategy.Volume = 1;
		strategy.WaitRulesOnStop = false;

		var sync = new Lock();
		var registered = new List<string>();
		var errors = new List<string>();
		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		strategy.OrderRegistering += order =>
		{
			using (sync.EnterScope())
				registered.Add(order.Security?.Id);
		};

		strategy.Error += (_, error) =>
		{
			using (sync.EnterScope())
				errors.Add($"Strategy: {error.Message}");
		};

		connector.Error += error =>
		{
			using (sync.EnterScope())
				errors.Add($"Connector: {error.Message}");
		};

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		strategy.Reset();
		await strategy.StartAsync(CancellationToken);
		connector.Connect();

		// The emulator replays only what someone asked for, and with nothing asked for it never reaches
		// the end of the window. The window is subscribed to here, so the replay is driven by the test
		// rather than by whether the template happens to subscribe to anything.
		foreach (var leg in declared)
		{
			foreach (var timeFrame in timeFrames)
				connector.Subscribe(new Subscription(timeFrame.TimeFrame(), leg));
		}

		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(
			stopped.Task,
			Task.Delay(TimeSpan.FromSeconds(60), CancellationToken));

		if (completed != stopped.Task)
		{
			connector.Disconnect();
			Fail($"{templateType.Name} did not finish its backtest in time.");
		}

		string[] orderedSecurities;
		string[] failures;

		using (sync.EnterScope())
		{
			orderedSecurities = [.. registered];
			failures = [.. errors];
		}

		IsTrue(failures.Length == 0,
			$"{templateType.Name} reported {failures.Length} error(s) while replaying: {string.Join("; ", failures)}");

		if (_nonTradingTemplates.TryGetValue(templateType.Name, out var reason))
		{
			// The exemption holds in the other direction too: a listed template has to really send
			// nothing, otherwise it belongs under the promise below.
			AreEqual(0, orderedSecurities.Length,
				$"{templateType.Name} is listed as non-trading ({reason}) yet sent {orderedSecurities.Length} order(s); hold it to the instruments it declares instead of excusing it.");

			return;
		}

		// Told apart on purpose: a window that produced no signal at all would be a broken harness,
		// not a template that forgets a leg.
		IsTrue(orderedSecurities.Length > 0,
			$"{templateType.Name} sent no order at all over {candleCount} candle(s), so the replay says nothing about the {declared.Count} instrument(s) it declares. Errors: {string.Join("; ", failures)}");

		var untouched = declared.Where(s => !orderedSecurities.Contains(s.Id)).Select(s => s.Id).ToArray();

		IsTrue(untouched.Length == 0,
			$"{templateType.Name} declares {declared.Count} instrument(s) and traded {declared.Count - untouched.Length} of them: nothing was sent against {string.Join(", ", untouched)}, which a user fills in, saves and optimizes over.");
	}

	// The parameters a template adds on top of Strategy. Every public property a template declares is
	// registered as a StrategyParam under the same name, which CompilationTests holds templates to.
	private static IStrategyParam[] GetTemplateParams(Strategy strategy)
	{
		var declaredNames = new HashSet<string>(StringComparer.InvariantCultureIgnoreCase);

		for (var type = strategy.GetType(); type != null && type != typeof(Strategy); type = type.BaseType)
		{
			foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
				declaredNames.Add(prop.Name);
		}

		return [.. strategy.Parameters.CachedValues.Where(p => declaredNames.Contains(p.Id))];
	}

	// A triangle wave with a period of 20 candles: a fast average crosses a slow one at every turn, so
	// a crossing template signals several times inside the short replayed window.
	private static TimeFrameCandleMessage[] BuildTriangleWave(SecurityId securityId, TimeSpan timeFrame, DateTime from, int count)
		=> [.. Enumerable.Range(0, count).Select(i =>
		{
			var phase = i % 20;
			var price = 100m + (phase < 10 ? phase : 20 - phase);
			var openTime = from + TimeSpan.FromTicks(timeFrame.Ticks * i);

			return new TimeFrameCandleMessage
			{
				SecurityId = securityId,
				TypedArg = timeFrame,
				DataType = timeFrame.TimeFrame(),
				OpenTime = openTime,
				HighTime = openTime,
				LowTime = openTime,
				CloseTime = openTime + timeFrame,
				OpenPrice = price,
				HighPrice = price + 1,
				LowPrice = price - 1,
				ClosePrice = price,
				TotalVolume = 100,
				State = CandleStates.Finished,
			};
		})];

	/// <summary>
	/// Tests that orders are generated during backtesting when SMA crossover occurs.
	/// </summary>
	[TestMethod]
	public async Task BacktestGeneratesOrders()
	{
		if (SkipIfNoHistoryData()) return;

		var run = await GetFullMonthRunAsync();

		var candlesReceived = run.ConnectorCandles;
		var subscriptionResponses = run.SubscriptionResponses;
		var connectionStates = run.ConnectionStates;
		var ordersReceived = run.OrderEvents;

		Console.WriteLine($"After strategy.Start, subscriptions: {run.SubscriptionsAfterStrategyStart.Length}");
		foreach (var sub in run.SubscriptionsAfterStrategyStart)
			Console.WriteLine(sub);

		Console.WriteLine($"After Connect, subscriptions: {run.SubscriptionsAfterConnect.Length}");
		foreach (var sub in run.SubscriptionsAfterConnect)
			Console.WriteLine(sub);

		// Track order registrations
		foreach (var registration in run.OrderRegistrations)
			Console.WriteLine(registration);

		// Debug output
		Console.WriteLine($"Connection states: {connectionStates.Join(" -> ")}");
		Console.WriteLine($"Candles received (connector): {candlesReceived}");
		Console.WriteLine($"Candles received (strategy): {run.StrategyCandles}");
		Console.WriteLine($"Finished candles (strategy): {run.StrategyFinishedCandles}");
		Console.WriteLine($"Subscription responses: {subscriptionResponses.Count}");
		Console.WriteLine($"Orders received: {ordersReceived.Count}");
		Console.WriteLine($"Final subscriptions: {run.FinalSubscriptionCount}");
		Console.WriteLine($"Final strategy state: {run.Strategy.ProcessState}");
		Console.WriteLine($"Strategy errors: {run.StrategyErrors.Join("; ")}");
		Console.WriteLine($"Strategy position: {run.Strategy.Position}");

		// Verify that orders were generated
		IsTrue(ordersReceived.Count > 0, $"Expected at least one order. Candles: {candlesReceived}, Subscriptions: {subscriptionResponses.Join("; ")}, Connection: {connectionStates.Join(" -> ")}");
	}

	/// <summary>
	/// Tests that trades are executed during backtesting.
	/// </summary>
	[TestMethod]
	public async Task BacktestGeneratesTrades()
	{
		if (SkipIfNoHistoryData()) return;

		var run = await GetFullMonthRunAsync();

		// Own trades are recorded by the shared run as their event-time stamps - one entry per
		// OwnTradeReceived notification, which is exactly what this test counts.
		var tradesReceived = run.OwnTradeTimes;

		// Verify that trades were executed
		IsTrue(tradesReceived.Count > 0, "Expected at least one trade to be executed");
	}

	/// <summary>
	/// Tests that PnL changes occur during backtesting.
	/// </summary>
	[TestMethod]
	[Timeout(180_000, CooperativeCancellation = true)]
	public async Task BacktestGeneratesPnLChanges()
	{
		if (SkipIfNoHistoryData()) return;

		var run = await GetFullMonthRunAsync();
		var strategy = run.Strategy;

		IsTrue(strategy.MyTrades.Any(), "Expected fills during the full-month backtest.");
		IsTrue(run.PnLEvents.Count > 0, "Expected profit updates during the backtest.");

		// The last quote can arrive between periodic updates. Once the strategy stops,
		// the final event and the report must include that quote and the same fees.
		var last = run.PnLEvents[^1];
		var manager = strategy.PnLManager;
		AreEqual(manager.RealizedPnL, last.Realized);
		AreEqual(manager.UnrealizedPnL, last.Unrealized);
		AreEqual(strategy.Commission, last.Commission);
		AreEqual(manager.RealizedPnL + manager.UnrealizedPnL, strategy.PnL);

		var net = last.Realized + last.Unrealized.GetValueOrDefault() - last.Commission.GetValueOrDefault();
		AreEqual(net, strategy.NetPnL);
		AreEqual(net, (decimal)strategy.StatisticManager.Parameters.Single(p => p.Type == StatisticParameterTypes.NetProfit).Value);
	}

	/// <summary>
	/// Tests that position changes occur during backtesting.
	/// </summary>
	[TestMethod]
	[Timeout(180_000, CooperativeCancellation = true)]
	public async Task BacktestGeneratesPositionChanges()
	{
		if (SkipIfNoHistoryData()) return;

		var run = await GetFullMonthRunAsync();
		var strategy = run.Strategy;

		var positionChanges = run.PositionValues;

		var tradeCount = strategy.MyTrades.Count();
		Console.WriteLine($"Trades: {tradeCount}, Position events: {positionChanges.Count}, Final position: {strategy.Position}");

		// The full-month SMA strategy is expected to trade; guard so the oracle is not vacuous.
		IsTrue(tradeCount > 0, "Expected trades so position movement can be verified");

		// Once trades occur there MUST be position events - the previous code skipped this check
		// entirely when no trades happened, masking a regression that drops position events.
		IsTrue(positionChanges.Count > 0, "Expected position changes when trades occurred");

		// The position must have actually moved away from flat at some point; a stream of only
		// zero values would mean fills never updated the position.
		IsTrue(positionChanges.Any(v => v != 0), "Expected a non-zero position after fills occurred");
	}

	/// <summary>
	/// Tests that statistics are tracked during backtesting.
	/// </summary>
	[TestMethod]
	[Timeout(180_000, CooperativeCancellation = true)]
	public async Task BacktestTracksStatistics()
	{
		if (SkipIfNoHistoryData()) return;

		var run = await GetFullMonthRunAsync();
		var strategy = run.Strategy;

		// Independently count order *registrations* exactly as the OrderCount statistic does:
		// OrderCountParameter.New(order) is invoked once per order when it first reaches a confirmed state
		// (Strategy.ProcessOrder => StatisticManager.AddNewOrder), and the statistic is monotonic (never
		// decremented). An order reaches Active/Done from a not-yet-confirmed state (None or Pending), so
		// count each order once the first time it is observed Active or Done. This is the true contract of
		// the OrderCount statistic and is deterministic for the fixed sample history.
		var counted = new HashSet<long>();
		var registeredOrderCount = 0;

		foreach (var order in run.OrderEvents)
		{
			var id = order.TransactionId;

			// An order reaches Active/Done from a not-yet-confirmed state (None or Pending); count each once
			// the first time it is observed in a confirmed state, mirroring the OrderCount statistic.
			if ((order.State == OrderStates.Active || order.State == OrderStates.Done) && counted.Add(id))
				registeredOrderCount++;
		}

		// Verify statistics manager is populated
		var statisticManager = strategy.StatisticManager;
		IsNotNull(statisticManager, "StatisticManager should not be null");

		// Note: Parameters is populated by the StatisticManager constructor
		// (StatisticParameterRegistry.CreateAll), so "Parameters.Count > 0" is always true and
		// proves nothing about the run. Instead assert the parameters were actually *updated*
		// by the backtest by cross-checking their values against the strategy's own state.

		var orders = strategy.Orders.ToList();
		var trades = strategy.MyTrades.ToList();

		// The full-month SMA strategy is expected to trade; if it did not, the assertions below
		// would be vacuous, so guard the data first.
		IsTrue(orders.Count > 0, $"Expected orders during backtest, got {orders.Count}");

		object StatValue(StatisticParameterTypes type)
			=> statisticManager.Parameters.First(p => p.Type == type).Value;

		// OrderCount statistic must equal the number of order *registrations* observed over the whole
		// run, NOT strategy.Orders.Count. The statistic is a monotonic cumulative counter incremented
		// once per registration (OrderCountParameter.New), while strategy.Orders is a recycled live
		// window: with the default OrdersKeepTime (1 day) Strategy.RecycleOrders evicts Done orders
		// older than ~1.5 days from the live collection, so over a full month strategy.Orders.Count is
		// far smaller than the all-time registration count. Comparing them is comparing two different
		// quantities. registeredOrderCount counts the same registrations the statistic does.
		var orderCountStat = (int)StatValue(StatisticParameterTypes.OrderCount);
		AreEqual(registeredOrderCount, orderCountStat,
			"OrderCount statistic must equal the number of order registrations observed");

		// Sanity: every order still present in the recycled live collection must have been registered,
		// so the live count can never exceed the cumulative registration count.
		IsTrue(orders.Count <= orderCountStat,
			$"Live order count {orders.Count} cannot exceed cumulative registrations {orderCountStat}");

		// TradeCount statistic counts closing trades (ClosedVolume > 0); it can never exceed the
		// total own trades and must be positive once trades have occurred.
		var tradeCountStat = (int)StatValue(StatisticParameterTypes.TradeCount);
		IsTrue(tradeCountStat >= 0 && tradeCountStat <= trades.Count,
			$"TradeCount statistic {tradeCountStat} must be within [0; own trades {trades.Count}]");

		// Commission statistic must equal the strategy's accumulated commission (0 here - no rules).
		var commissionStat = (decimal)StatValue(StatisticParameterTypes.Commission);
		AreEqual(strategy.Commission ?? 0m, commissionStat, "Commission statistic must match strategy commission");
	}

	/// <summary>
	/// Tests that commission rules are applied during backtesting.
	/// </summary>
	[TestMethod]
	[Timeout(180_000, CooperativeCancellation = true)]
	public async Task BacktestAppliesCommission()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryEndDate;

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		// Add commission rule: a flat ABSOLUTE 0.001 currency units per trade.
		// CommissionTradeRule.Value is a Unit; with the default Absolute type it is NOT a percent -
		// ICommissionRule.GetValue returns the value as-is (see ICommissionRule.GetValue), so each
		// own trade is charged exactly 0.001, independent of price/volume.
		const decimal perTradeCommission = 0.001m;
		connector.EmulationAdapter.Settings.CommissionRules = [new CommissionTradeRule { Value = perTradeCommission }];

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

		// Start strategy before emulation (like BaseOptimizer.StartIteration)
		strategy.WaitRulesOnStop = false;
		strategy.Reset();
		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(2), CancellationToken));

		if (completed != tcs.Task)
		{
			connector.Disconnect();
			Fail("Backtest did not complete in time");
		}

		var tradeCount = strategy.MyTrades.Count();
		Console.WriteLine($"Trades: {tradeCount}, Commission: {strategy.Commission}");

		// The full-month SMA strategy is expected to trade; without trades the commission oracle
		// would be vacuous, so require fills first.
		IsTrue(tradeCount > 0, "Expected trades to occur so commission can be verified");

		// Each own trade is charged a flat absolute commission, so the strategy's accumulated
		// commission must be exactly perTradeCommission * tradeCount. This catches a wrong sign or
		// magnitude in the emulator's commission handling (MarketEmulator -> CommissionManager).
		IsNotNull(strategy.Commission, "Commission should be tracked when trades occurred");
		AreEqual(perTradeCommission * tradeCount, strategy.Commission.Value,
			$"Commission must equal {perTradeCommission} * {tradeCount} trades");
	}

	/// <summary>
	/// Tests that emulation properly finishes and sets IsFinished flag.
	/// </summary>
	[TestMethod]
	public async Task BacktestSetsIsFinished()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryBeginDate.AddDays(6); // Short period for faster test

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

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

		// Start strategy before emulation (like BaseOptimizer.StartIteration)
		strategy.WaitRulesOnStop = false;
		strategy.Reset();
		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(1), CancellationToken));

		if (completed != tcs.Task)
		{
			connector.Disconnect();
			Fail("Backtest did not complete in time");
		}

		// Verify that IsFinished is set properly
		IsTrue(connector.IsFinished, "IsFinished should be true after successful completion");
	}

	/// <summary>
	/// Tests that progress events are raised during backtesting.
	/// </summary>
	[TestMethod]
	[Timeout(180_000, CooperativeCancellation = true)]
	public async Task BacktestRaisesProgressEvents()
	{
		if (SkipIfNoHistoryData()) return;

		var run = await GetFullMonthRunAsync();

		var progressValues = run.ProgressValues;

		// Verify that progress events were raised
		IsTrue(progressValues.Count > 0, "Expected progress events to be raised");

		// The run reached ChannelStates.Stopped (full completion), so progress MUST reach 100%.
		// A softer threshold (e.g. 50%) would silently pass a regression where ProgressChanged
		// stops short of 100% (e.g. a broken final calculation in HistoryMessageAdapter).
		var maxProgress = progressValues.Max();
		IsTrue(maxProgress >= 100, $"Completed backtest must report 100% progress, got {maxProgress}%");
	}

	/// <summary>
	/// Tests that strategy can be suspended and resumed during backtesting.
	/// </summary>
	[TestMethod]
	public async Task BacktestCanBeSuspendedAndResumed()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryEndDate;

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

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

		var startedTcs = new TaskCompletionSource<bool>();
		var suspendedTcs = new TaskCompletionSource<bool>();
		var stoppedTcs = new TaskCompletionSource<bool>();

		connector.StateChanged2 += state =>
		{
			switch (state)
			{
				case ChannelStates.Started:
					startedTcs.TrySetResult(true);
					break;
				case ChannelStates.Suspended:
					suspendedTcs.TrySetResult(true);
					break;
				case ChannelStates.Stopped:
					stoppedTcs.TrySetResult(true);
					break;
			}
		};

		// Start strategy before emulation (like BaseOptimizer.StartIteration)
		strategy.WaitRulesOnStop = false;
		strategy.Reset();
		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		// Wait for started
		await Task.WhenAny(startedTcs.Task, Task.Delay(TimeSpan.FromSeconds(10), CancellationToken));

		if (!startedTcs.Task.IsCompleted)
		{
			connector.Disconnect();
			Fail("Backtest did not start in time");
		}

		// Suspend
		await connector.SuspendAsync(CancellationToken);

		// Wait for suspended
		await Task.WhenAny(suspendedTcs.Task, Task.Delay(TimeSpan.FromSeconds(10), CancellationToken));

		if (!suspendedTcs.Task.IsCompleted)
		{
			connector.Disconnect();
			Fail("Backtest did not suspend in time");
		}

		AreEqual(ChannelStates.Suspended, connector.State, "State should be Suspended");

		// Resume
		await connector.StartAsync(CancellationToken);

		// Wait for completion
		await Task.WhenAny(stoppedTcs.Task, Task.Delay(TimeSpan.FromMinutes(5), CancellationToken));

		if (!stoppedTcs.Task.IsCompleted)
		{
			connector.Disconnect();
			Fail("Backtest did not complete after resume in time");
		}

		connector.IsFinished.AssertTrue("IsFinished should be true after completion");
	}

	/// <summary>
	/// Suspending a backtest must actually halt the historical replay: while suspended no
	/// new data may be delivered. Reproduces the bug where Pause only flips the connector
	/// state to Suspended but the replay keeps feeding candles/ticks.
	/// </summary>
	[TestMethod]
	public async Task BacktestSuspendHaltsReplay()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		// One week is enough to suspend in the middle of the replay and still resume it to completion.
		// The rest of the month only lengthened the post-resume tail (the replay is suspended within the
		// first second, as soon as the first candle arrives) without exercising anything more.
		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryBeginDate.AddDays(7);

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		var dataCount = 0;

		var firstCandleTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		using var suspendIssued = new ManualResetEventSlim(false);

		// Every candle built from the replayed ticks bumps the counter. The handler runs on the replay
		// thread, so parking the first one here parks the replay, and the suspend below is issued
		// against a run that is provably still going. The week replays in a few seconds, so without
		// that latch the suspend only wins by being scheduled first, which a loaded machine decides.
		connector.CandleReceived += (sub, candle) =>
		{
			Interlocked.Increment(ref dataCount);

			if (firstCandleTcs.TrySetResult(true))
				suspendIssued.Wait(TimeSpan.FromMinutes(1));
		};

		// Deliberately NOT IsFinishedOnly: the raw (still forming) candle stream is exactly the channel
		// through which the "pause keeps feeding data" regression leaks.
		connector.Subscribe(new Subscription(TimeSpan.FromMinutes(1).TimeFrame(), security)
		{
			MarketData =
			{
				BuildFrom = DataType.Ticks,
				BuildMode = MarketDataBuildModes.Build,
			}
		});

		var startedTcs = new TaskCompletionSource<bool>();
		var suspendedTcs = new TaskCompletionSource<bool>();
		var stoppedTcs = new TaskCompletionSource<bool>();

		connector.StateChanged2 += state =>
		{
			switch (state)
			{
				case ChannelStates.Started:
					startedTcs.TrySetResult(true);
					break;
				case ChannelStates.Suspended:
					suspendedTcs.TrySetResult(true);
					break;
				case ChannelStates.Stopped:
					stoppedTcs.TrySetResult(true);
					break;
			}
		};

		connector.Connect();
		await connector.StartAsync(CancellationToken);

		await Task.WhenAny(startedTcs.Task, Task.Delay(TimeSpan.FromSeconds(10), CancellationToken));
		IsTrue(startedTcs.Task.IsCompleted, "Backtest did not start in time");

		// Wait for the replay to reach its first candle and park there. The budget only bounds how long
		// the replay may take to produce anything - once the latch is set it stays set, so a late
		// wake-up here cannot make the test miss its moment.
		await Task.WhenAny(firstCandleTcs.Task, Task.Delay(TimeSpan.FromMinutes(1), CancellationToken));
		IsTrue(firstCandleTcs.Task.IsCompleted, "No data received before suspend");

		AreEqual(ChannelStates.Started, connector.State, "Replay must still be running when it is suspended");

		try
		{
			await connector.SuspendAsync(CancellationToken);
		}
		finally
		{
			suspendIssued.Set();
		}

		await Task.WhenAny(suspendedTcs.Task, Task.Delay(TimeSpan.FromSeconds(10), CancellationToken));
		IsTrue(suspendedTcs.Task.IsCompleted, "Backtest did not suspend in time");
		AreEqual(ChannelStates.Suspended, connector.State, "State should be Suspended");

		// let any in-flight dispatch settle, then snapshot
		await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
		var countAtSuspend = Volatile.Read(ref dataCount);

		// stay suspended for a real-time window: nothing must change
		await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken);
		var countAfter = Volatile.Read(ref dataCount);

		AreEqual(countAtSuspend, countAfter, $"No data must be delivered while suspended (before={countAtSuspend}, after={countAfter})");

		// resume and run to completion
		await connector.StartAsync(CancellationToken);

		await Task.WhenAny(stoppedTcs.Task, Task.Delay(TimeSpan.FromMinutes(5), CancellationToken));
		IsTrue(stoppedTcs.Task.IsCompleted, "Backtest did not complete after resume");
		connector.IsFinished.AssertTrue("IsFinished should be true after completion");
	}

	// Same SMA crossover logic as the WPF history-testing sample: subscribe candles built from the
	// chosen source (storage candles / ticks / level1), and on a crossover place a limit order at
	// the candle close.
	private class WpfSmaStrategy : Strategy
	{
		private bool? _isShortLessThenLong;

		public int LongSma { get; set; } = 80;
		public int ShortSma { get; set; } = 10;
		public DataType CandleType { get; set; } = TimeSpan.FromMinutes(1).TimeFrame();
		public DataType BuildFrom { get; set; }
		public Level1Fields? BuildField { get; set; }

		protected override void OnReseted()
		{
			base.OnReseted();
			_isShortLessThenLong = null;
		}

		protected override void OnStarted2(DateTime time)
		{
			base.OnStarted2(time);

			var subscription = new Subscription(CandleType, Security)
			{
				MarketData =
				{
					IsFinishedOnly = true,
					BuildFrom = BuildFrom,
					BuildMode = BuildFrom is null ? MarketDataBuildModes.LoadAndBuild : MarketDataBuildModes.Build,
					BuildField = BuildField,
				}
			};

			var longSma = new SMA { Length = LongSma };
			var shortSma = new SMA { Length = ShortSma };

			SubscribeCandles(subscription)
				.Bind(longSma, shortSma, OnProcess)
				.Start();
		}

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
				var price = candle.ClosePrice;

				if (direction == Sides.Buy)
					BuyLimit(price, volume);
				else
					SellLimit(price, volume);

				_isShortLessThenLong = isShortLessThenLong;
			}
		}
	}

	/// <summary>
	/// Candle build sources the WPF history-testing sample offers for the SMA strategy.
	/// </summary>
	public enum SmaBuildSources
	{
		/// <summary>
		/// Candles loaded from storage (no building).
		/// </summary>
		Candles,

		/// <summary>
		/// Candles built from ticks.
		/// </summary>
		Ticks,

		/// <summary>
		/// Candles built from the level1 spread middle.
		/// </summary>
		Spread,
	}

	/// <summary>
	/// Runs the WPF-sample SMA strategy over the first 7 days of real history in the given mode
	/// (candles, ticks or level1/spread) and verifies no own trade fills outside the candle it
	/// belongs to - i.e. no trade gets drawn off the candles, which is what the stale synthesized
	/// order book used to cause. The three modes are fully independent runs, so they are separate
	/// cases and execute in parallel instead of one after another inside a single method.
	/// </summary>
	/// <param name="source">Candle build source under test.</param>
	[TestMethod]
	[DataRow(SmaBuildSources.Candles)]
	[DataRow(SmaBuildSources.Ticks)]
	[DataRow(SmaBuildSources.Spread)]
	public async Task BacktestTradesStayWithinCandlesAllModes(SmaBuildSources source)
	{
		if (SkipIfNoHistoryData()) return;

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryBeginDate.AddDays(7);
		var tf = TimeSpan.FromMinutes(1);

		var name = $"{source}";

		DataType buildFrom = source switch
		{
			SmaBuildSources.Candles => null,
			SmaBuildSources.Ticks => DataType.Ticks,
			SmaBuildSources.Spread => DataType.Level1,
			_ => throw new ArgumentOutOfRangeException(nameof(source), source, "Unknown build source."),
		};

		var buildField = source == SmaBuildSources.Spread ? Level1Fields.SpreadMiddle : (Level1Fields?)null;

		var security = CreateTestSecurity();
		security.PriceStep = 0.01m;
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		var candles = new List<(DateTimeOffset open, decimal low, decimal high)>();
		var trades = new List<(DateTimeOffset time, decimal price, decimal limit, Sides side)>();

		connector.CandleReceived += (s, c) =>
		{
			if (c.State == CandleStates.Finished)
				candles.Add((c.OpenTime, c.LowPrice, c.HighPrice));
		};
		connector.OwnTradeReceived += (s, t) => trades.Add((t.Trade.ServerTime, t.Trade.Price, t.Order.Price, t.Order.Side));

		var strategy = new WpfSmaStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			Volume = 1,
			CandleType = tf.TimeFrame(),
			LongSma = 80,
			ShortSma = 10,
			BuildFrom = buildFrom,
			BuildField = buildField,
		};

		var stoppedTcs = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stoppedTcs.TrySetResult(true);
		};

		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		await Task.WhenAny(stoppedTcs.Task, Task.Delay(TimeSpan.FromMinutes(5), CancellationToken));
		IsTrue(stoppedTcs.Task.IsCompleted, $"[{name}] backtest did not complete in time");

		await strategy.StopAsync(CancellationToken);

		var outOfCandle = 0;
		var maxDev = 0m;
		var examples = new List<string>();

		var window = TimeSpan.FromMinutes(2);

		foreach (var (time, price, limit, side) in trades)
		{
			// Use the price range over a small window around the trade time. A limit order acts
			// on the finished candle M but the own trade is stamped at the M+1 boundary, so a
			// strict single-candle match would flag a normal fill across that boundary; the
			// window only catches fills that are genuinely off the market.
			var lo = decimal.MaxValue;
			var hi = decimal.MinValue;

			foreach (var c in candles)
			{
				if (c.open + tf <= time - window || c.open >= time + window)
					continue;

				if (c.low < lo) lo = c.low;
				if (c.high > hi) hi = c.high;
			}

			if (hi < lo)
				continue;

			var dev = price < lo ? lo - price : price > hi ? price - hi : 0m;

			// a fill more than 0.5% of price outside the windowed range is clearly off the market
			if (dev > price * 0.005m)
			{
				outOfCandle++;
				if (dev > maxDev) maxDev = dev;
				if (examples.Count < 5)
					examples.Add($"{side} fill={price} limit={limit} range=[{lo};{hi}] dev={dev}");
			}
		}

		Console.WriteLine($"[{name}] candles={candles.Count} trades={trades.Count} outOfCandle={outOfCandle} maxDev={maxDev}");
		foreach (var e in examples)
			Console.WriteLine($"    [{name}] {e}");

		AreEqual(0, outOfCandle, $"[{name}] {outOfCandle} trade(s) filled outside their candle range");
	}

	/// <summary>
	/// Three strategies share a connector and portfolio. Two also share a security.
	/// </summary>
	[TestMethod]
	[Timeout(180_000, CooperativeCancellation = true)]
	public async Task BacktestWithMultipleSecurities()
	{
		if (SkipIfNoHistoryData()) return;

		var security1 = CreateTestSecurity();
		var security2 = new Security { Id = Paths.HistoryDefaultSecurity2 };

		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security1, security2]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryBeginDate.AddDays(14);

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		// Track finished candles per security so we can prove BOTH instruments were actually
		// replayed - not just that the strategies were stopped (which the handler does itself).
		var secId1 = security1.Id.ToSecurityId();
		var secId2 = security2.Id.ToSecurityId();
		var candles1 = 0;
		var candles2 = 0;

		connector.CandleReceived += (sub, candle) =>
		{
			if (candle.State != CandleStates.Finished)
				return;

			if (candle.SecurityId == secId1)
				Interlocked.Increment(ref candles1);
			else if (candle.SecurityId == secId2)
				Interlocked.Increment(ref candles2);
		};

		SmaStrategy CreateStrategy(Security security, int shortPeriod) => new()
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			Volume = 1,
			CandleType = TimeSpan.FromMinutes(1).TimeFrame(),
			Long = 80,
			Short = shortPeriod,
			WaitRulesOnStop = false,
		};

		using var first = CreateStrategy(security1, 30);
		using var second = CreateStrategy(security2, 30);
		using var third = CreateStrategy(security2, 20);
		var strategies = new[] { first, second, third };

		// Record submissions independently of the connector's notifications. Completed
		// orders can be recycled before the end of the replay.
		var runs = strategies.Select(strategy => new
		{
			Strategy = strategy,
			Submitted = new SynchronizedList<Order>(),
			Reported = new SynchronizedList<long>(),
			Fills = new SynchronizedList<MyTrade>(),
		}).ToArray();

		var tcs = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				tcs.TrySetResult(true);
		};

		foreach (var run in runs)
		{
			var strategy = run.Strategy;
			strategy.Reset();
			strategy.OrderRegistering += order => run.Submitted.Add(order);
			strategy.OrderReceived += (_, order) => run.Reported.Add(order.TransactionId);
			strategy.OwnTradeReceived += (_, trade) => run.Fills.Add(trade);
			await strategy.StartAsync(CancellationToken);
		}

		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(2), CancellationToken));

		if (completed != tcs.Task)
		{
			connector.Disconnect();
			Fail("Backtest did not complete in time");
		}

		foreach (var strategy in strategies)
			await strategy.StopAsync(CancellationToken);

		Console.WriteLine($"Candles: {security1.Id}={candles1}, {security2.Id}={candles2}");

		foreach (var run in runs)
		{
			var strategy = run.Strategy;
			var owner = $"{strategy.Security.Id} SMA {strategy.Short}/{strategy.Long}";
			var expected = run.Submitted.Select(order => order.TransactionId).ToHashSet();
			var reported = run.Reported.Distinct().ToArray();
			var fills = run.Fills.ToArray();
			Console.WriteLine($"{owner}: submitted={expected.Count}, reported={reported.Length}, fills={fills.Length}");

			AreEqual(ProcessStates.Stopped, strategy.ProcessState, owner);
			IsTrue(expected.Count > 0, $"No orders submitted by {owner}");
			AreEquivalent(expected.ToArray(), reported, $"Order notifications for {owner}");
			IsTrue(fills.Length > 0, $"No fills for {owner}");
			IsTrue(fills.All(t => expected.Contains(t.Order.TransactionId)), $"Foreign fills reported to {owner}");
			AreEqual(fills.Sum(t => t.GetPosition()), strategy.Position, $"Net position for {owner}");
		}

		// The real point of a multi-security backtest: data for BOTH securities must be replayed.
		// The previous test would pass even if security2 stayed completely silent (no subscription,
		// no data) because the stop handler stops the strategies itself.
		IsTrue(candles1 > 0, $"Expected finished candles for {security1.Id}, got {candles1}");
		IsTrue(candles2 > 0, $"Expected finished candles for {security2.Id}, got {candles2}");
	}

	/// <summary>
	/// Tests that event times are monotonically increasing within each event type during backtesting.
	/// Checks:
	/// - Trade times (ServerTime from execution message) are monotonic
	/// - PnL times are monotonic
	/// - Order ServerTime is monotonic
	/// Note: Position events are NOT checked because they include both fill-based changes
	/// and market-price-driven value updates from multiple emulator sources (stored candle
	/// processing, order matching, ProcessTime). These sources output position changes at
	/// different emulated times that aren't guaranteed to arrive in chronological order
	/// (e.g., a pending order fill at T2 can generate a position update after a candle at T3).
	/// </summary>
	[TestMethod]
	public async Task BacktestEventTimesAreMonotonicallyIncreasing()
	{
		if (SkipIfNoHistoryData()) return;

		var run = await GetFullMonthRunAsync();

		// Track times per event type
		DateTime? lastOrderTime = null;
		DateTime? lastTradeTime = null;
		DateTime? lastPnLTime = null;
		DateTimeOffset? lastCandleTime = null;

		var tradeTimeErrors = new List<string>();
		var pnlTimeErrors = new List<string>();
		var orderTimeErrors = new List<string>();
		var candleTimeErrors = new List<string>();

		var orderCount = 0;
		var tradeCount = 0;
		var pnlCount = 0;
		var candleCount = 0;

		// The shared run recorded each stream in delivery order, so replaying the recordings checks
		// exactly the same sequences the per-event handlers used to see live.
		foreach (var order in run.OrderEvents)
		{
			// Uses ServerTime (set by emulator on each state change) instead of
			// Time (set once at registration). ServerTime reflects when the emulator
			// actually processed the state transition.
			var time = order.Time;
			orderCount++;

			if (lastOrderTime.HasValue && time < lastOrderTime.Value)
			{
				orderTimeErrors.Add($"Order[{orderCount}] ServerTime decreased: {lastOrderTime.Value:O} -> {time:O} (TxId={order.TransactionId}, State={order.State})");
			}
			lastOrderTime = time;
		}

		foreach (var time in run.OwnTradeTimes)
		{
			tradeCount++;

			if (lastTradeTime.HasValue && time < lastTradeTime.Value)
			{
				tradeTimeErrors.Add($"Trade[{tradeCount}] time decreased: {lastTradeTime.Value:O} -> {time:O}");
			}
			lastTradeTime = time;
		}

		foreach (var time in run.FinishedCandleOpenTimes)
		{
			candleCount++;

			if (lastCandleTime.HasValue && time < lastCandleTime.Value)
			{
				candleTimeErrors.Add($"Candle[{candleCount}] OpenTime decreased: {lastCandleTime.Value:O} -> {time:O}");
			}
			lastCandleTime = time;
		}

		foreach (var pnl in run.PnLEvents)
		{
			var time = pnl.Time;
			pnlCount++;

			if (lastPnLTime.HasValue && time < lastPnLTime.Value)
			{
				pnlTimeErrors.Add($"PnL[{pnlCount}] time decreased: {lastPnLTime.Value:O} -> {time:O}");
			}
			lastPnLTime = time;
		}

		var totalEvents = orderCount + tradeCount + pnlCount + candleCount;
		IsTrue(totalEvents > 0, "Expected to receive some events");

		Console.WriteLine($"Events: Orders={orderCount}, Trades={tradeCount}, PnL={pnlCount}, Candles={candleCount}");

		// Check within-type monotonicity for orders, trades, PnL, and candles
		var allErrors = new List<string>();
		allErrors.AddRange(orderTimeErrors);
		allErrors.AddRange(tradeTimeErrors);
		allErrors.AddRange(pnlTimeErrors);
		allErrors.AddRange(candleTimeErrors);

		if (allErrors.Count > 0)
		{
			Fail($"Time ordering violations detected:\n{allErrors.Take(20).JoinN()}");
		}
	}

	/// <summary>
	/// Tests that backtesting with VerifyMode enabled completes successfully (no violations detected in normal flow).
	/// </summary>
	[TestMethod]
	public async Task BacktestWithVerifyModeCompletes()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryBeginDate.AddDays(7); // Short period

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime, verifyMode: true);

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
		Exception caughtException = null;

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				tcs.TrySetResult(true);
		};

		connector.Error += ex =>
		{
			caughtException = ex;
			tcs.TrySetResult(false);
		};

		strategy.WaitRulesOnStop = false;
		strategy.Reset();
		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(1), CancellationToken));

		if (completed != tcs.Task)
		{
			connector.Disconnect();
			Fail("Backtest did not complete in time");
		}

		// Should complete without VerifyMode throwing
		IsNull(caughtException, $"No exception expected with VerifyMode, but got: {caughtException?.Message}");
		IsTrue(connector.IsFinished, "Backtest should be marked finished");
	}

	/// <summary>
	/// Tests that two emulation runs with same deterministic settings produce identical
	/// output messages from the <see cref="MarketEmulator"/>.
	/// Verifies emulator-level determinism: given identical input (same history data,
	/// same random seed, same initial IDs), the emulator produces bit-identical output.
	/// Does NOT include strategy feedback (order placement) because the full Connector
	/// adapter chain contains DateTime.UtcNow calls in subscription management that
	/// introduce unavoidable non-determinism in transaction IDs.
	/// </summary>
	[TestMethod]
	public async Task BacktestWithSameRandomSeedProducesIdenticalMessages()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryBeginDate.AddDays(3); // Short period for faster test

		const int randomSeed = 42;

		// Run emulation and collect emulator output messages.
		// Uses deterministic connector (PassThroughMessageChannel) for synchronous processing.
		async Task<List<Message>> RunEmulation(bool verifyMode)
		{
			var messages = new List<Message>();

			await using var connector = CreateDeterministicConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime, verifyMode);

			var emulator = (MarketEmulator)connector.EmulationAdapter.Emulator;
			emulator.RandomProvider = new DefaultEmulationRandomizer(randomSeed);

			// Set deterministic initial IDs — EmulationMessageAdapter constructor
			// seeds these from DateTime.UtcNow.Ticks which changes between runs.
			// MarketEmulator.Reset() applies these to OrderIdGenerator/TradeIdGenerator.
			connector.EmulationAdapter.Settings.InitialOrderId = 100;
			connector.EmulationAdapter.Settings.InitialTradeId = 100;

			// Capture emulator output messages
			emulator.NewOutMessageAsync += (msg, ct) =>
			{
				// Skip non-deterministic messages
				if (msg is TimeMessage or ResetMessage)
					return default;

				messages.Add(msg.TypedClone());
				return default;
			};

			var tcs = new TaskCompletionSource<bool>();
			connector.StateChanged2 += state =>
			{
				if (state == ChannelStates.Stopped)
					tcs.TrySetResult(true);
			};

			// Subscribe to candles to trigger history data replay through emulator
			connector.Connected += () =>
			{
				connector.Subscribe(new Subscription(TimeSpan.FromMinutes(1).TimeFrame(), security));
			};

			connector.Connect();
			await connector.StartAsync(CancellationToken);

			var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(1), CancellationToken));

			if (completed != tcs.Task)
				Fail("Emulation did not complete in time");

			return messages;
		}

		// Run twice with same seed
		var messages1 = await RunEmulation(verifyMode: true);
		var messages2 = await RunEmulation(verifyMode: true);

		// Compare using existing CheckEqual method
		messages1.Count.AssertEqual(messages2.Count);

		for (var i = 0; i < messages1.Count; i++)
			Helper.CheckEqual(messages1[i], messages2[i]);
	}

	/// <summary>
	/// Tests that VerifyMode does not change emulation results (same random seed).
	/// Verifies emulator-level determinism: given identical input, VerifyMode=true
	/// and VerifyMode=false produce bit-identical output.
	/// Does NOT include strategy feedback (order placement) because the full Connector
	/// adapter chain contains DateTime.UtcNow calls in subscription management that
	/// introduce unavoidable non-determinism in transaction IDs.
	/// </summary>
	[TestMethod]
	public async Task BacktestVerifyModeDoesNotAffectResults()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryBeginDate.AddDays(3); // Short period

		const int randomSeed = 42;

		// Run emulation and collect emulator output messages.
		// Uses deterministic connector (PassThroughMessageChannel) for synchronous processing.
		async Task<List<Message>> RunEmulation(bool verifyMode)
		{
			var messages = new List<Message>();

			await using var connector = CreateDeterministicConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime, verifyMode);

			var emulator = (MarketEmulator)connector.EmulationAdapter.Emulator;
			emulator.RandomProvider = new DefaultEmulationRandomizer(randomSeed);

			// Set deterministic initial IDs — EmulationMessageAdapter constructor
			// seeds these from DateTime.UtcNow.Ticks which changes between runs.
			// MarketEmulator.Reset() applies these to OrderIdGenerator/TradeIdGenerator.
			connector.EmulationAdapter.Settings.InitialOrderId = 100;
			connector.EmulationAdapter.Settings.InitialTradeId = 100;

			// Capture emulator output messages
			emulator.NewOutMessageAsync += (msg, ct) =>
			{
				// Skip non-deterministic messages
				if (msg is TimeMessage or ResetMessage)
					return default;

				messages.Add(msg.TypedClone());
				return default;
			};

			var tcs = new TaskCompletionSource<bool>();
			connector.StateChanged2 += state =>
			{
				if (state == ChannelStates.Stopped)
					tcs.TrySetResult(true);
			};

			// Subscribe to candles to trigger history data replay through emulator
			connector.Connected += () =>
			{
				connector.Subscribe(new Subscription(TimeSpan.FromMinutes(1).TimeFrame(), security));
			};

			connector.Connect();
			await connector.StartAsync(CancellationToken);

			var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(1), CancellationToken));

			if (completed != tcs.Task)
				Fail("Emulation did not complete in time");

			return messages;
		}

		// Run with VerifyMode on and off
		var messagesWithVerify = await RunEmulation(verifyMode: true);
		var messagesWithoutVerify = await RunEmulation(verifyMode: false);

		// Compare using existing CheckEqual method
		messagesWithVerify.Count.AssertEqual(messagesWithoutVerify.Count);

		for (var i = 0; i < messagesWithVerify.Count; i++)
			Helper.CheckEqual(messagesWithVerify[i], messagesWithoutVerify[i]);
	}

	/// <summary>
	/// Tests MarketEmulator in isolation - without history, without channels.
	/// Verifies that order registration produces ExecutionMessage.
	/// </summary>
	[TestMethod]
	public async Task MarketEmulator_OrderRegistration_ProducesExecutionMessage()
	{
		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var exchangeProvider = new InMemoryExchangeInfoProvider();

		var emulator = new MarketEmulator(secProvider, pfProvider, exchangeProvider, new IncrementalIdGenerator())
		{
			Settings = { MatchOnTouch = true }
		};

		var messages = new List<Message>();
		emulator.NewOutMessageAsync += (msg, ct) =>
		{
			messages.Add(msg);
			return default;
		};

		// Cast to interface for SendInMessageAsync
		var adapter = (IMarketEmulator)emulator;

		// Connect
		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);

		// Set security info with initial price
		var now = DateTime.UtcNow;
		await adapter.SendInMessageAsync(new Level1ChangeMessage
		{
			SecurityId = security.ToSecurityId(),
			ServerTime = now,
		}
		.TryAdd(Level1Fields.LastTradePrice, 100m)
		.TryAdd(Level1Fields.BestBidPrice, 99m)
		.TryAdd(Level1Fields.BestAskPrice, 101m), CancellationToken);

		// Register order
		var orderMsg = new OrderRegisterMessage
		{
			TransactionId = emulator.TransactionIdGenerator.GetNextId(),
			SecurityId = security.ToSecurityId(),
			PortfolioName = portfolio.Name,
			Side = Sides.Buy,
			Price = 100m,
			Volume = 1,
			OrderType = OrderTypes.Limit,
		};

		await adapter.SendInMessageAsync(orderMsg, CancellationToken);

		// Check that we got an ExecutionMessage for the order
		var execMsgs = messages.OfType<ExecutionMessage>()
			.Where(e => e.TransactionId == orderMsg.TransactionId || e.OriginalTransactionId == orderMsg.TransactionId)
			.ToList();

		Console.WriteLine($"Total messages: {messages.Count}");
		Console.WriteLine($"ExecutionMessages for order: {execMsgs.Count}");
		foreach (var e in execMsgs)
			Console.WriteLine($"  ExecMsg: HasOrderInfo={e.HasOrderInfo}, HasTradeInfo={e.HasTradeInfo}, State={e.OrderState}, OrigTransId={e.OriginalTransactionId}");

		execMsgs.Count.AssertGreater(0, "Expected at least one ExecutionMessage for the order");
		execMsgs.Count(e => e.HasOrderInfo).AssertEqual(1, "Expected ExecutionMessage with order info");
	}

	/// <summary>
	/// Tests SubscriptionOnlineMessageAdapter + MarketEmulator chain.
	/// Verifies that ExecutionMessage gets subscription IDs after OrderStatus subscription.
	/// </summary>
	[TestMethod]
	public async Task SubscriptionOnlineAdapter_SetsSubscriptionIdsOnExecutionMessage()
	{
		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var exchangeProvider = new InMemoryExchangeInfoProvider();

		var emulator = new MarketEmulator(secProvider, pfProvider, exchangeProvider, new IncrementalIdGenerator())
		{
			Settings = { MatchOnTouch = true }
		};

		// Wrap emulator with adapter then SubscriptionOnlineMessageAdapter
		var emulatorAdapter = new MarketEmulatorAdapter(emulator, new IncrementalIdGenerator());
		var subscriptionAdapter = new SubscriptionOnlineMessageAdapter(emulatorAdapter);

		var messages = new List<Message>();
		subscriptionAdapter.NewOutMessageAsync += (msg, ct) =>
		{
			messages.Add(msg);
			return default;
		};

		var adapter = (IMessageAdapter)subscriptionAdapter;

		// Connect
		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);

		// Subscribe to OrderStatus (transactions)
		var orderStatusTransId = emulator.TransactionIdGenerator.GetNextId();
		await adapter.SendInMessageAsync(new OrderStatusMessage
		{
			TransactionId = orderStatusTransId,
			IsSubscribe = true,
		}, CancellationToken);

		// Set security info with initial price
		var now = DateTime.UtcNow;
		await adapter.SendInMessageAsync(new Level1ChangeMessage
		{
			SecurityId = security.ToSecurityId(),
			ServerTime = now,
		}
		.TryAdd(Level1Fields.LastTradePrice, 100m)
		.TryAdd(Level1Fields.BestBidPrice, 99m)
		.TryAdd(Level1Fields.BestAskPrice, 101m), CancellationToken);

		// Register order
		var orderTransId = emulator.TransactionIdGenerator.GetNextId();
		var orderMsg = new OrderRegisterMessage
		{
			TransactionId = orderTransId,
			SecurityId = security.ToSecurityId(),
			PortfolioName = portfolio.Name,
			Side = Sides.Buy,
			Price = 100m,
			Volume = 1,
			OrderType = OrderTypes.Limit,
		};

		await adapter.SendInMessageAsync(orderMsg, CancellationToken);

		// Check that ExecutionMessage has subscription IDs
		var execMsgs = messages.OfType<ExecutionMessage>()
			.Where(e => e.OriginalTransactionId == orderTransId)
			.ToList();

		Console.WriteLine($"Total messages: {messages.Count}");
		Console.WriteLine($"ExecutionMessages for order: {execMsgs.Count}");
		foreach (var e in execMsgs)
		{
			var ids = e.GetSubscriptionIds();
			Console.WriteLine($"  ExecMsg: HasOrderInfo={e.HasOrderInfo}, State={e.OrderState}, SubscriptionIds=[{ids.Select(x => $"{x}").JoinComma()}]");
		}

		IsTrue(execMsgs.Count > 0, "Expected at least one ExecutionMessage for the order");

		// The key assertion: ExecutionMessage should have subscription IDs set
		var execWithIds = execMsgs.Where(e => e.GetSubscriptionIds().Length > 0).ToList();
		Console.WriteLine($"ExecutionMessages with subscription IDs: {execWithIds.Count}");
		IsTrue(execWithIds.Count > 0, "Expected ExecutionMessage to have subscription IDs from OrderStatus subscription");
	}

	/// <summary>
	/// Tests EmulationMessageAdapter with isEmulationOnly=true.
	/// Verifies that ExecutionMessage gets subscription IDs through the full internal chain.
	/// </summary>
	[TestMethod]
	public async Task EmulationMessageAdapter_EmulationOnly_SetsSubscriptionIds()
	{
		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var exchangeProvider = new InMemoryExchangeInfoProvider();

		// Create a PassThrough adapter as inner adapter
		var innerAdapter = new PassThroughMessageAdapter(new IncrementalIdGenerator());

		// Create EmulationMessageAdapter with isEmulationOnly=true
		// Use PassThroughMessageChannel for simpler synchronous testing
		var channel = new PassThroughMessageChannel();
		var emulationAdapter = new EmulationMessageAdapter(
			innerAdapter,
			channel,
			isEmulationOnly: true,
			secProvider,
			pfProvider,
			exchangeProvider)
		{
			OwnInnerAdapter = false // Test without outer adapter chain
		};

		emulationAdapter.Settings.MatchOnTouch = true;

		var messages = new List<Message>();
		emulationAdapter.NewOutMessageAsync += (msg, ct) =>
		{
			messages.Add(msg);
			return default;
		};

		var adapter = (IMessageAdapter)emulationAdapter;

		// Use emulator's transaction ID generator to avoid conflicts
		var idGen = emulationAdapter.TransactionIdGenerator;

		// Connect
		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);

		// Subscribe to OrderStatus (transactions) - use ID starting from 1000 to avoid conflicts
		var orderStatusTransId = 1000L;
		await adapter.SendInMessageAsync(new OrderStatusMessage
		{
			TransactionId = orderStatusTransId,
			IsSubscribe = true,
		}, CancellationToken);

		// Set security info with initial price (goes to emulator)
		var now = DateTime.UtcNow;
		await adapter.SendInMessageAsync(new Level1ChangeMessage
		{
			SecurityId = security.ToSecurityId(),
			ServerTime = now,
		}
		.TryAdd(Level1Fields.LastTradePrice, 100m)
		.TryAdd(Level1Fields.BestBidPrice, 99m)
		.TryAdd(Level1Fields.BestAskPrice, 101m), CancellationToken);

		messages.Clear(); // Clear connect/subscription messages

		// Register order - use explicit high ID to avoid conflicts
		var orderTransId = 2000L;
		var orderMsg = new OrderRegisterMessage
		{
			TransactionId = orderTransId,
			SecurityId = security.ToSecurityId(),
			PortfolioName = portfolio.Name,
			Side = Sides.Buy,
			Price = 100m,
			Volume = 1,
			OrderType = OrderTypes.Limit,
		};

		await adapter.SendInMessageAsync(orderMsg, CancellationToken);

		// Check that ExecutionMessage has subscription IDs
		var execMsgs = messages.OfType<ExecutionMessage>()
			.Where(e => e.OriginalTransactionId == orderTransId)
			.ToList();

		Console.WriteLine($"Total messages: {messages.Count}");
		Console.WriteLine($"ExecutionMessages for order: {execMsgs.Count}");
		foreach (var e in execMsgs)
		{
			var ids = e.GetSubscriptionIds();
			Console.WriteLine($"  ExecMsg: HasOrderInfo={e.HasOrderInfo}, State={e.OrderState}, SubscriptionIds=[{ids.Select(x => $"{x}").JoinComma()}]");
		}

		IsTrue(execMsgs.Count > 0, "Expected at least one ExecutionMessage for the order");

		// The key assertion: ExecutionMessage should have subscription IDs set
		var execWithIds = execMsgs.Where(e => e.GetSubscriptionIds().Length > 0).ToList();
		Console.WriteLine($"ExecutionMessages with subscription IDs: {execWithIds.Count}");
		IsTrue(execWithIds.Count > 0, "Expected ExecutionMessage to have subscription IDs from OrderStatus subscription");
	}

	/// <summary>
	/// A venue reports the account it keeps: every position with its entry price and floating profit, under the
	/// portfolio subscription that asked for it. The emulated venue keeps that account itself, so its reports have
	/// to reach the subscriber rather than be replaced by positions recounted from the trades on the way out.
	/// </summary>
	[TestMethod]
	public async Task EmulationAdapter_ReportsThePositionsOfTheEmulatedAccount()
	{
		var security = CreateTestSecurity();
		var secId = security.ToSecurityId();
		var portfolio = CreateTestPortfolio();
		var messages = new List<Message>();
		var adapter = CreateAccountEmulationAdapter(security, portfolio, messages);
		var now = DateTime.UtcNow;

		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);
		await adapter.SendInMessageAsync(new PortfolioLookupMessage { TransactionId = _accountLookupId, IsSubscribe = true }, CancellationToken);
		await adapter.SendInMessageAsync(Quote(secId, now, 99m, 101m), CancellationToken);
		await adapter.SendInMessageAsync(MarketBuy(secId, portfolio, now), CancellationToken);

		var opened = messages.OfType<PositionChangeMessage>().LastOrDefault(m => m.SecurityId == secId);

		IsNotNull(opened, "the emulated venue must report the position the fill opened");
		IsTrue(opened.GetSubscriptionIds().Contains(_accountLookupId), "the position is reported under the portfolio subscription");
		AreEqual(101m, opened.TryGetDecimal(PositionChangeTypes.AveragePrice));
		AreEqual(-2m, opened.TryGetDecimal(PositionChangeTypes.UnrealizedPnL), "bought at the ask of 101, the position is marked at the bid of 99");
	}

	/// <summary>
	/// The emulated account is the portfolio it stands for, so it starts with that portfolio's money: after a fill
	/// the venue reports the portfolio's money moved by the fill, not a balance counted up from nothing.
	/// </summary>
	[TestMethod]
	public async Task EmulationAdapter_TheEmulatedAccountStartsWithThePortfolioMoney()
	{
		var security = CreateTestSecurity();
		var secId = security.ToSecurityId();
		var portfolio = CreateTestPortfolio();
		portfolio.CurrentValue = 1000m;
		var messages = new List<Message>();
		var adapter = CreateAccountEmulationAdapter(security, portfolio, messages);
		var now = DateTime.UtcNow;

		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);
		await adapter.SendInMessageAsync(new PortfolioLookupMessage { TransactionId = _accountLookupId, IsSubscribe = true }, CancellationToken);
		await adapter.SendInMessageAsync(Quote(secId, now, 99m, 101m), CancellationToken);
		await adapter.SendInMessageAsync(MarketBuy(secId, portfolio, now), CancellationToken);

		var account = messages.OfType<PositionChangeMessage>().LastOrDefault(m => m.IsMoney());

		IsNotNull(account, "the fill must report the account");
		AreEqual(998m, account.TryGetDecimal(PositionChangeTypes.CurrentValue),
			"a thousand in the portfolio, and the position bought at 101 is worth 99 at the bid");
	}

	private const long _accountLookupId = 1000;

	// An emulation-only adapter of its own over one security and one portfolio, recording what it sends out.
	private static IMessageAdapter CreateAccountEmulationAdapter(Security security, Portfolio portfolio, List<Message> messages)
	{
		var adapter = new EmulationMessageAdapter(
			new PassThroughMessageAdapter(new IncrementalIdGenerator()),
			new PassThroughMessageChannel(),
			isEmulationOnly: true,
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			new InMemoryExchangeInfoProvider())
		{
			OwnInnerAdapter = false,
		};

		adapter.NewOutMessageAsync += (message, _) =>
		{
			messages.Add(message);
			return default;
		};

		return adapter;
	}

	private static Level1ChangeMessage Quote(SecurityId securityId, DateTime time, decimal bid, decimal ask)
		=> new Level1ChangeMessage
		{
			SecurityId = securityId,
			ServerTime = time,
			LocalTime = time,
		}
		.TryAdd(Level1Fields.BestBidPrice, bid)
		.TryAdd(Level1Fields.BestAskPrice, ask);

	private static OrderRegisterMessage MarketBuy(SecurityId securityId, Portfolio portfolio, DateTime time)
		=> new()
		{
			TransactionId = 2000,
			SecurityId = securityId,
			PortfolioName = portfolio.Name,
			Side = Sides.Buy,
			Volume = 1,
			OrderType = OrderTypes.Market,
			LocalTime = time,
		};

	// An emulation adapter built the way a live one is: an inner adapter of its own, an incoming
	// channel, and the three providers the emulator needs.
	private static EmulationMessageAdapter CreateEmulationAdapter(IMessageChannel channel)
	{
		return new(
			new PassThroughMessageAdapter(new IncrementalIdGenerator()),
			channel,
			isEmulationOnly: true,
			new CollectionSecurityProvider([CreateTestSecurity()]),
			new CollectionPortfolioProvider([CreateTestPortfolio()]),
			new InMemoryExchangeInfoProvider())
		{
			OwnInnerAdapter = false,
		};
	}

	[TestMethod]
	public async Task EmulationAdapter_MixedMode_RoutesOrdersByPortfolio()
	{
		var security = CreateTestSecurity();
		var livePortfolio = new Portfolio { Name = "LIVE" };
		var simulatorPortfolio = Portfolio.CreateSimulator();
		var inner = new RecordingPassThroughMessageAdapter();

		using var adapter = new EmulationMessageAdapter(
			inner,
			new PassThroughMessageChannel(),
			isEmulationOnly: false,
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([livePortfolio, simulatorPortfolio]),
			new InMemoryExchangeInfoProvider())
		{
			OwnInnerAdapter = true,
		};

		static OrderRegisterMessage Order(long transactionId, SecurityId securityId, string portfolioName)
			=> new()
			{
				TransactionId = transactionId,
				SecurityId = securityId,
				PortfolioName = portfolioName,
				Side = Sides.Buy,
				Price = 100m,
				Volume = 1m,
			};

		var before = adapter.Emulator.ProcessedMessageCount;

		await adapter.SendInMessageAsync(Order(7001, security.ToSecurityId(), livePortfolio.Name), CancellationToken);

		inner.InMessages.OfType<OrderRegisterMessage>().Select(m => m.TransactionId).AssertEqual([7001L]);
		adapter.Emulator.ProcessedMessageCount.AssertEqual(before,
			"a live portfolio order belongs to the live inner adapter in mixed mode");

		await adapter.SendInMessageAsync(Order(7002, security.ToSecurityId(), simulatorPortfolio.Name), CancellationToken);

		inner.InMessages.OfType<OrderRegisterMessage>().Select(m => m.TransactionId).AssertEqual([7001L],
			"the Simulator order must not be sent to the live venue");
		IsGreater(adapter.Emulator.ProcessedMessageCount, before,
			"the Simulator portfolio selects the emulator even when a live inner adapter is owned");

		var afterOrders = adapter.Emulator.ProcessedMessageCount;

		await adapter.SendInMessageAsync(new OrderGroupCancelMessage
		{
			TransactionId = 7003,
			PortfolioName = livePortfolio.Name,
		}, CancellationToken);

		inner.InMessages.OfType<OrderGroupCancelMessage>().Select(m => m.TransactionId).AssertEqual([7003L]);
		adapter.Emulator.ProcessedMessageCount.AssertEqual(afterOrders,
			"a group cancellation for a live portfolio belongs to the live inner adapter");

		await adapter.SendInMessageAsync(new OrderGroupCancelMessage
		{
			TransactionId = 7004,
			PortfolioName = simulatorPortfolio.Name,
		}, CancellationToken);

		inner.InMessages.OfType<OrderGroupCancelMessage>().Select(m => m.TransactionId).AssertEqual([7003L],
			"a group cancellation for Simulator must not reach the live venue");
		IsGreater(adapter.Emulator.ProcessedMessageCount, afterOrders,
			"a group cancellation for Simulator belongs to the emulator");

		var beforeUnscopedCancel = adapter.Emulator.ProcessedMessageCount;

		await adapter.SendInMessageAsync(new OrderGroupCancelMessage
		{
			TransactionId = 7005,
		}, CancellationToken);

		inner.InMessages.OfType<OrderGroupCancelMessage>().Select(m => m.TransactionId).AssertEqual([7003L, 7005L],
			"an unscoped group cancellation covers the live side of mixed mode");
		IsGreater(adapter.Emulator.ProcessedMessageCount, beforeUnscopedCancel,
			"an unscoped group cancellation also covers the emulated side of mixed mode");
	}

	/// <summary>
	/// A copy of a configured emulation adapter emulates on the same terms as the original.
	/// </summary>
	[TestMethod]
	public async Task EmulationAdapter_Clone_KeepsSettings()
	{
		var adapter = CreateEmulationAdapter(new PassThroughMessageChannel());

		var settings = adapter.Settings;

		settings.Latency = TimeSpan.FromMilliseconds(250);
		settings.MatchOnTouch = true;
		settings.CheckMoney = true;
		settings.CheckShortable = true;
		settings.MaxDepth = 7;
		settings.SpreadSize = 3;
		settings.IsSpreadCentered = true;
		settings.Failing = 12.5;
		settings.CandlePrice = EmulationCandlePrices.Close;

		var clone = (EmulationMessageAdapter)await adapter.CloneAsync(CancellationToken);

		// These are the same values Save/Load carries across a restart, so they are what the
		// adapter is: a copy that fills on touch when the original does not, or checks money when
		// the original does not, backtests a different strategy.
		AreEqual(TimeSpan.FromMilliseconds(250), clone.Settings.Latency);
		IsTrue(clone.Settings.MatchOnTouch, "the copy fills on touch, as the original does");
		IsTrue(clone.Settings.CheckMoney, "the copy checks money, as the original does");
		IsTrue(clone.Settings.CheckShortable, "the copy checks shortable, as the original does");
		AreEqual(7, clone.Settings.MaxDepth);
		AreEqual(3, clone.Settings.SpreadSize);
		IsTrue(clone.Settings.IsSpreadCentered, "the copy centres the spread, as the original does");
		AreEqual(12.5, clone.Settings.Failing);
		AreEqual(EmulationCandlePrices.Close, clone.Settings.CandlePrice);
	}

	/// <summary>
	/// The copy carries its own settings, not a second reference to the original's.
	/// </summary>
	[TestMethod]
	public async Task EmulationAdapter_Clone_SettingsAreItsOwn()
	{
		var adapter = CreateEmulationAdapter(new PassThroughMessageChannel());
		adapter.Settings.MaxDepth = 7;

		var clone = (EmulationMessageAdapter)await adapter.CloneAsync(CancellationToken);
		clone.Settings.MaxDepth = 9;

		// Retuning one run must not retune the other.
		AreEqual(7, adapter.Settings.MaxDepth, "the original keeps the depth it was given");
		AreNotSame(adapter.Settings, clone.Settings);
		AreNotSame(adapter.Emulator, clone.Emulator);
	}

	/// <summary>
	/// Work handed to one emulation adapter stays with it and does not reach the copy.
	/// </summary>
	[TestMethod]
	public async Task EmulationAdapter_Clone_DoesNotShareTheWork()
	{
		var adapter = CreateEmulationAdapter(new PassThroughMessageChannel());
		var clone = (EmulationMessageAdapter)await adapter.CloneAsync(CancellationToken);

		var time = new DateTime(2026, 09, 09, 10, 00, 00, DateTimeKind.Utc);

		await ((IMessageAdapter)adapter).SendInMessageAsync(new Level1ChangeMessage
		{
			SecurityId = CreateTestSecurity().ToSecurityId(),
			ServerTime = time,
			LocalTime = time,
		}.TryAdd(Level1Fields.LastTradePrice, 100m), CancellationToken);

		// One message sent to one adapter is one message of work. Two emulators fed from the same
		// message means two books, two sets of orders and two sets of fills where the caller asked
		// for one, and the copy - which was sent nothing - has to have nothing to show.
		AreEqual(1L, adapter.Emulator.ProcessedMessageCount, "the adapter the message was sent to processed it");
		AreEqual(0L, clone.Emulator.ProcessedMessageCount, "the copy was sent nothing and processed nothing");
	}

	/// <summary>
	/// Disposing the emulation adapter detaches it from its emulator chain. Work still moving through
	/// the incoming channel afterwards must not be raised out of an adapter its owner has torn down.
	/// </summary>
	[TestMethod]
	public async Task EmulationAdapter_Dispose_StopsRaisingOutMessages()
	{
		var adapter = CreateEmulationAdapter(new PassThroughMessageChannel());
		var target = (IMessageAdapter)adapter;

		var securityId = CreateTestSecurity().ToSecurityId();
		var portfolioName = CreateTestPortfolio().Name;
		var time = new DateTime(2026, 09, 09, 10, 00, 00, DateTimeKind.Utc);

		var received = new List<Message>();
		adapter.NewOutMessageAsync += (msg, ct) => { received.Add(msg); return default; };

		OrderRegisterMessage NewOrder(long transId) => new()
		{
			TransactionId = transId,
			SecurityId = securityId,
			PortfolioName = portfolioName,
			Side = Sides.Buy,
			Price = 100m,
			Volume = 1,
			OrderType = OrderTypes.Limit,
			LocalTime = time,
		};

		await target.SendInMessageAsync(new ConnectMessage(), CancellationToken);
		await target.SendInMessageAsync(new Level1ChangeMessage
		{
			SecurityId = securityId,
			ServerTime = time,
			LocalTime = time,
		}
		.TryAdd(Level1Fields.LastTradePrice, 100m)
		.TryAdd(Level1Fields.BestBidPrice, 99m)
		.TryAdd(Level1Fields.BestAskPrice, 101m), CancellationToken);

		received.Clear();

		await target.SendInMessageAsync(NewOrder(1000), CancellationToken);

		// Without an answer here the probe below proves nothing - the chain has to be live first.
		IsTrue(received.Count > 0, "the live adapter has to raise what the emulator answered");

		adapter.Dispose();
		received.Clear();

		await target.SendInMessageAsync(NewOrder(1001), CancellationToken);

		AreEqual(0, received.Count, $"the disposed adapter kept raising: {received.Select(m => $"{m.Type}").JoinComma()}");
	}

	/// <summary>
	/// A backtest is an experiment, and an experiment has to be repeatable: the same data through the
	/// same settings with the same random seed has to come back as the same run, down to the numbers
	/// on the orders and the trades it reports. A user compares a rerun against the run before it -
	/// after a change to a strategy, or against a stored reference log - and numbers drawn from the
	/// clock the run happened to start at make every rerun differ from the one it is compared to for a
	/// reason that has nothing to do with what was being tested.
	/// </summary>
	[TestMethod]
	public async Task SameSeedProducesTheSameOrderAndTradeIds()
	{
		const int randomSeed = 42;
		const long orderTransId = 1000;

		var securityId = CreateTestSecurity().ToSecurityId();
		var portfolioName = CreateTestPortfolio().Name;
		var time = new DateTime(2026, 09, 09, 10, 00, 00, DateTimeKind.Utc);

		// One run: the same instrument, the same quote, the same order, the same seed.
		async Task<(string orderIds, string tradeIds)> RunAsync()
		{
			var adapter = CreateEmulationAdapter(new PassThroughMessageChannel());
			var target = (IMessageAdapter)adapter;

			var emulator = (MarketEmulator)adapter.Emulator;
			emulator.RandomProvider = new DefaultEmulationRandomizer(randomSeed);

			var received = new List<Message>();
			emulator.NewOutMessageAsync += (msg, ct) => { received.Add(msg); return default; };

			// A run starts where a real one starts: the reset is what puts the identifier generators
			// back to where the settings say the run begins.
			await target.SendInMessageAsync(new ResetMessage(), CancellationToken);
			await target.SendInMessageAsync(new ConnectMessage(), CancellationToken);

			await target.SendInMessageAsync(new Level1ChangeMessage
			{
				SecurityId = securityId,
				ServerTime = time,
				LocalTime = time,
			}
			.TryAdd(Level1Fields.LastTradePrice, 100m)
			.TryAdd(Level1Fields.BestBidPrice, 99m)
			.TryAdd(Level1Fields.BestAskPrice, 101m), CancellationToken);

			// A buy at the ask, so the run has both an accepted order and a fill to report.
			await target.SendInMessageAsync(new OrderRegisterMessage
			{
				TransactionId = orderTransId,
				SecurityId = securityId,
				PortfolioName = portfolioName,
				Side = Sides.Buy,
				Price = 101m,
				Volume = 1,
				OrderType = OrderTypes.Limit,
				LocalTime = time,
			}, CancellationToken);

			var mine = received
				.OfType<ExecutionMessage>()
				.Where(m => m.OriginalTransactionId == orderTransId)
				.ToArray();

			var orderIds = mine.Where(m => m.OrderId is not null).Select(m => m.OrderId.Value.ToString()).Distinct().JoinComma();
			var tradeIds = mine.Where(m => m.TradeId is not null).Select(m => m.TradeId.Value.ToString()).JoinComma();

			adapter.Dispose();

			return (orderIds, tradeIds);
		}

		var first = await RunAsync();

		// The second run is started at a later instant, the way a rerun always is.
		var startedAt = DateTime.UtcNow.Ticks;
		SpinWait.SpinUntil(() => DateTime.UtcNow.Ticks != startedAt);

		var second = await RunAsync();

		IsNotEmpty(first.orderIds, "the run has to number the order it accepted, or there is nothing to compare");
		IsNotEmpty(first.tradeIds, "and the fill it reported");

		AreEqual(first.orderIds, second.orderIds,
			$"the same run twice has to number its orders the same way: [{first.orderIds}] then [{second.orderIds}]");
		AreEqual(first.tradeIds, second.tradeIds,
			$"and its trades: [{first.tradeIds}] then [{second.tradeIds}]");
	}

	[TestMethod]
	[DataRow(false)]
	[DataRow(true)]
	[Timeout(30000, CooperativeCancellation = true)]
	public async Task EmulationAdapter_LiveCandleUpdatesDoNotReplayTheOpenOrRepeatAtTheClose(bool withDepth)
	{
		var security = CreateTestSecurity();
		var id = security.ToSecurityId();
		var feed = new MockHistoryAdapter();
		var errors = new List<Exception>();
		using var adapter = CreateBookAdapter(feed, security, [], errors, emulationOnly: false);
		var updates = new List<(CandleStates state, decimal close)>();
		adapter.NewOutMessageAsync += (message, _) =>
		{
			if (message is CandleMessage candle)
				updates.Add((candle.State, candle.ClosePrice));

			return default;
		};

		var frame = TimeSpan.FromMinutes(1);
		const long subscriptionId = 501;
		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);
		if (withDepth)
		{
			await adapter.SendInMessageAsync(new MarketDataMessage
			{
				SecurityId = id, TransactionId = 500, DataType2 = DataType.MarketDepth, IsSubscribe = true,
			}, CancellationToken);
		}

		await adapter.SendInMessageAsync(new MarketDataMessage
		{
			SecurityId = id, TransactionId = subscriptionId,
			DataType2 = frame.TimeFrame(), IsSubscribe = true, IsFinishedOnly = false,
		}, CancellationToken);

		var start = DateTime.UtcNow;
		ValueTask Feed(int seconds, decimal close, CandleStates state = CandleStates.Active)
			=> feed.ReplayAsync(new TimeFrameCandleMessage
			{
				SecurityId = id, SubscriptionId = withDepth ? subscriptionId : 0, OriginalTransactionId = subscriptionId,
				TypedArg = frame, OpenTime = start, CloseTime = start + frame, LocalTime = start.AddSeconds(seconds),
				OpenPrice = 48980.60m, HighPrice = 48999m, LowPrice = close, ClosePrice = close,
				TotalVolume = seconds, State = state,
			}, CancellationToken);

		await Feed(26, 48970m);
		await Feed(32, 48945.70m);
		await Feed(45, 48916.90m);
		await Feed(60, 48916.90m, CandleStates.Finished);
		IsEmpty(errors, errors.FirstOrDefault()?.ToString());
		AreEqual(new[]
		{
			(CandleStates.Active, 48970m), (CandleStates.Active, 48945.70m),
			(CandleStates.Active, 48916.90m), (CandleStates.Finished, 48916.90m),
		}, updates.ToArray(), string.Join(", ", updates));
	}

	public static IEnumerable<object[]> LiveCandleVolumes => [[10, 11], [4, 11], [10, 10]];

	[TestMethod]
	[DynamicData(nameof(LiveCandleVolumes))]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task LiveCandleRevisionsDoNotRefillConsumedLiquidity(int bought, int finalVolume)
	{
		var frame = TimeSpan.FromMinutes(1);
		var start = Paths.HistoryBeginDate;

		TimeFrameCandleMessage Bar(DateTime open, CandleStates state, int volume)
			=> new()
			{
				TypedArg = frame, State = state, OpenTime = open, CloseTime = open + frame,
				LocalTime = state == CandleStates.Active ? open.AddSeconds(1) : open + frame,
				OpenPrice = 100m, HighPrice = 100m, LowPrice = 100m, ClosePrice = 100m, TotalVolume = volume,
			};

		await AssertLiveCandleFillsAsync(Sides.Buy, frame,
		[
			(Bar(start, CandleStates.Active, 10), bought, bought),
			(Bar(start, CandleStates.Finished, finalVolume), finalVolume, finalVolume - bought),
			(Bar(start + frame, CandleStates.Active, 3), 3m, 3m),
		]);
	}

	[TestMethod]
	[DataRow(Sides.Buy)]
	[DataRow(Sides.Sell)]
	[Timeout(30_000, CooperativeCancellation = true)]
	public async Task LiveCandleRevisionsMatchTheVolumeOfTheUnderlyingMinutes(Sides side)
	{
		if (SkipIfNoHistoryData()) return;

		var id = CreateTestSecurity().ToSecurityId();
		var minute = TimeSpan.FromMinutes(1);
		var frame = TimeSpan.FromMinutes(5);
		var builder = new TimeFrameCandleBuilder(new InMemoryExchangeInfoProvider());
		var compressor = new BiggerTimeFrameCandleCompressor(new MarketDataMessage
		{
			SecurityId = id, DataType2 = frame.TimeFrame(), IsSubscribe = true,
		}, builder, minute.TimeFrame());

		var updates = new List<(CandleMessage, decimal, decimal)>();
		var start = Paths.HistoryBeginDate;
		var storage = GetHistoryStorage().GetTimeFrameCandleMessageStorage(id, minute);
		await foreach (var bar in storage.LoadAsync(start, start.AddHours(1)).WithCancellation(CancellationToken))
		{
			var update = compressor.Process(bar).Last().TypedClone();
			update.LocalTime = bar.OpenTime + minute;

			// Sweep the available book on every revision. Only the new minute can add liquidity.
			updates.Add((update, update.TotalVolume, bar.TotalVolume));
		}

		IsTrue(updates.Count >= 60);
		await AssertLiveCandleFillsAsync(side, frame, updates);
	}

	private async Task AssertLiveCandleFillsAsync(Sides side, TimeSpan frame, IEnumerable<(CandleMessage Update, decimal Request, decimal Expected)> updates)
	{
		var security = CreateTestSecurity();
		security.PriceStep = 0.1m;
		security.VolumeStep = 0.001m;
		var id = security.ToSecurityId();
		var feed = new MockHistoryAdapter();
		var errors = new List<Exception>();
		using var adapter = CreateBookAdapter(feed, security, [], errors, emulationOnly: false);
		adapter.Settings.IncreaseDepthVolume = false;
		var fills = new List<ExecutionMessage>();
		adapter.NewOutMessageAsync += (message, _) =>
		{
			if (message is ExecutionMessage exec && exec.DataType == DataType.Transactions && exec.HasTradeInfo())
				fills.Add(exec);

			return default;
		};

		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);
		const long subscriptionId = 501;
		await adapter.SendInMessageAsync(new MarketDataMessage
		{
			TransactionId = subscriptionId, SecurityId = id, DataType2 = frame.TimeFrame(), IsSubscribe = true, IsFinishedOnly = false,
		}, CancellationToken);

		// The live connection starts now. Keep the original market times and intervals between arrivals.
		var offset = DateTime.UtcNow - Paths.HistoryBeginDate;
		var transactionId = subscriptionId;
		foreach (var (update, request, expected) in updates)
		{
			update.LocalTime += offset;
			update.SecurityId = id;
			update.OriginalTransactionId = subscriptionId;
			await feed.ReplayAsync(update, CancellationToken);
			fills.Clear();
			await adapter.SendInMessageAsync(new OrderRegisterMessage
			{
				TransactionId = ++transactionId, SecurityId = id, Side = side, Volume = request, LocalTime = update.LocalTime,
				OrderType = OrderTypes.Market, PortfolioName = Messages.Extensions.SimulatorPortfolioName,
			}, CancellationToken);

			IsEmpty(errors, errors.FirstOrDefault()?.ToString());
			AreEqual(expected, fills.Where(f => f.OriginalTransactionId == transactionId).Sum(f => f.TradeVolume.Value),
				$"{side} at {update.LocalTime - offset:O}, cumulative volume {update.TotalVolume}");
		}
	}

	private static EmulationMessageAdapter CreateBookAdapter(MockHistoryAdapter history, Security security, List<QuoteChangeMessage> books, List<Exception> errors, bool emulationOnly = true)
	{
		var adapter = new EmulationMessageAdapter(
			history, new PassThroughMessageChannel(), emulationOnly,
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([CreateTestPortfolio()]),
			new InMemoryExchangeInfoProvider()) { OwnInnerAdapter = true };

		adapter.NewOutMessageAsync += (message, _) =>
		{
			if (message is ErrorMessage error)
				errors.Add(error.Error);

			if (message is QuoteChangeMessage book)
				books.Add(book);

			return default;
		};

		return adapter;
	}

	[TestMethod]
	[DataRow(false, true)]
	[DataRow(true, true)]
	[DataRow(true, false)]
	public async Task EmulationAdapter_OneUsableBookPerUpdate(bool inParts, bool emulationOnly)
	{
		var security = CreateTestSecurity();
		var id = security.ToSecurityId();
		var history = new MockHistoryAdapter();
		var books = new List<QuoteChangeMessage>();
		var errors = new List<Exception>();
		using var adapter = CreateBookAdapter(history, security, books, errors, emulationOnly);

		const long subscriptionId = 501;
		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);
		var request = new MarketDataMessage
		{
			SecurityId = id,
			IsSubscribe = true,
			TransactionId = subscriptionId,
			DataType2 = DataType.MarketDepth,
		};
		await adapter.SendInMessageAsync(request, CancellationToken);
		IsFalse(request.DoNotBuildOrderBookIncrement);

		var time = DateTime.UtcNow;
		ValueTask Feed(QuoteChangeStates? state, QuoteChange[] bids, QuoteChange[] asks)
			=> history.ReplayAsync(new QuoteChangeMessage
			{
				SecurityId = id,
				LocalTime = time,
				ServerTime = time,
				State = state,
				Bids = bids,
				Asks = asks,
				SubscriptionId = subscriptionId,
			}, CancellationToken);

		if (inParts)
		{
			await Feed(QuoteChangeStates.SnapshotStarted, [new(99m, 4m)], []);
			AreEqual(0, books.Count, "A partial snapshot must not reach a strategy.");
			await Feed(QuoteChangeStates.SnapshotComplete, [], [new(101m, 5m)]);
		}
		else
			await Feed(null, [new(99m, 4m)], [new(101m, 5m)]);

		AreEqual(0, errors.Count, errors.FirstOrDefault()?.Message);
		AreEqual(1, books.Count);
		time = time.AddSeconds(37);
		await Feed(inParts ? QuoteChangeStates.Increment : null, [new(99m, 2m)], inParts ? [] : [new(101m, 5m)]);

		AreEqual(0, errors.Count, errors.FirstOrDefault()?.Message);
		AreEqual(2, books.Count);
		foreach (var book in books)
		{
			IsTrue(book.IsFinal());
			AreEqual(id, book.SecurityId);
			AreEqual(subscriptionId, book.GetSubscriptionIds().Single());
			AreEqual(5m, book.Group(2m).Asks.Single().Volume, "An unchanged ask remains in the book.");
		}

		AreEqual(4m, books[0].Bids.Single().Volume);
		AreEqual(2m, books[1].Bids.Single().Volume);
		AreEqual(time, books[1].ServerTime);
	}

	[TestMethod]
	[DataRow(false, false)]
	[DataRow(true, false)]
	[DataRow(true, true)]
	public async Task EmulationAdapter_IndependentDepthRequestKeepsItsOwnData(bool raw, bool shared)
	{
		var security = CreateTestSecurity();
		var id = security.ToSecurityId();
		var history = new MockHistoryAdapter();
		var books = new List<QuoteChangeMessage>();
		var errors = new List<Exception>();
		using var adapter = CreateBookAdapter(history, security, books, errors);
		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);
		var request = new MarketDataMessage
		{
			SecurityId = id,
			IsSubscribe = true,
			TransactionId = 502,
			DataType2 = DataType.MarketDepth,
			Count = raw ? null : 1,
			DoNotBuildOrderBookIncrement = raw,
		};
		await adapter.SendInMessageAsync(request, CancellationToken);
		var time = DateTime.UtcNow;

		if (shared)
		{
			await adapter.SendInMessageAsync(new MarketDataMessage
			{
				SecurityId = id, IsSubscribe = true, TransactionId = 501, DataType2 = DataType.MarketDepth,
			}, CancellationToken);

			time = DateTime.UtcNow;
			await history.ReplayAsync(new QuoteChangeMessage
			{
				SecurityId = id, LocalTime = time, ServerTime = time, SubscriptionId = 501,
				State = QuoteChangeStates.SnapshotComplete,
				Bids = [new(99m, 1m)], Asks = [new(101m, 5m)],
			}, CancellationToken);
			AreEqual(1, books.Count);
			books.Clear();
		}

		var update = new QuoteChangeMessage
		{
			SecurityId = id, LocalTime = time, ServerTime = time,
			State = raw ? QuoteChangeStates.Increment : null,
			Bids = [new(99m, 4m)],
		};
		update.SetSubscriptionIds(shared ? [501, 502] : [502]);
		await history.ReplayAsync(update, CancellationToken);

		AreEqual(0, errors.Count, errors.FirstOrDefault()?.Message);
		AreEqual(shared ? 2 : 1, books.Count);
		var own = books.Single(book => book.GetSubscriptionIds().Single() == 502);
		AreEqual(update.State, own.State);
		AreEqual(raw, request.DoNotBuildOrderBookIncrement);
		if (shared)
		{
			var complete = books.Single(book => book.GetSubscriptionIds().Single() == 501);
			IsTrue(complete.IsFinal());
			AreEqual(5m, complete.Asks.Single().Volume);
		}
	}

	/// <summary>
	/// Mock adapter that behaves like HistoryMessageAdapter - responds to subscriptions but doesn't echo.
	/// </summary>
	private class MockHistoryAdapter : MessageAdapter
	{
		public List<string> ReceivedMessages { get; } = [];

		public ValueTask ReplayAsync(Message message, CancellationToken cancellationToken)
			=> SendOutMessageAsync(message, cancellationToken);

		public MockHistoryAdapter() : base(new IncrementalIdGenerator())
		{
			this.AddTransactionalSupport();
			this.AddMarketDataSupport();
			this.AddSupportedMessage(MessageTypes.SecurityLookup, null);
			this.AddSupportedMessage(MessageTypes.PortfolioLookup, null);
			this.AddSupportedMessage(MessageTypes.OrderStatus, null);
			this.AddSupportedMessage(MessageTypes.MarketData, null);
			this.AddSupportedMessage(MessageTypes.OrderRegister, null);
			this.AddSupportedMessage(MessageTypes.OrderCancel, null);
			this.AddSupportedMarketDataType(DataType.Level1);
			this.AddSupportedMarketDataType(DataType.Ticks);
			this.AddSupportedMarketDataType(DataType.MarketDepth);
		}

		public override bool IsAllDownloadingSupported(DataType dataType)
			=> dataType == DataType.Transactions || dataType == DataType.PositionChanges || base.IsAllDownloadingSupported(dataType);

		public override ValueTask SendInMessageAsync(Message message, CancellationToken cancellationToken)
		{
			ReceivedMessages.Add($"{message.Type}");
			Console.WriteLine($"[MockHistoryAdapter IN] {message.Type}");

			// Respond to subscription messages like HistoryMessageAdapter would
			if (message is ISubscriptionMessage subscrMsg && subscrMsg.IsSubscribe)
			{
				Console.WriteLine($"  -> Responding to subscription TransId={subscrMsg.TransactionId}");
				// Send response
				_ = SendOutMessageAsync(subscrMsg.TransactionId.CreateSubscriptionResponse(), cancellationToken);
				_ = SendOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = subscrMsg.TransactionId }, cancellationToken);
			}
			else if (message.Type == MessageTypes.Connect)
			{
				_ = SendOutMessageAsync(new ConnectMessage(), cancellationToken);
			}
			// Other messages - just ignore (history adapter would read from storage)
			return default;
		}
	}

	/// <summary>
	/// Test EmulationMessageAdapter + BasketMessageAdapter chain.
	/// This is closer to real backtest setup.
	/// </summary>
	[TestMethod]
	public async Task EmulationMessageAdapter_WithBasket_TraceIDs()
	{
		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var exchangeProvider = new InMemoryExchangeInfoProvider();

		var innerAdapter = new MockHistoryAdapter();

		// Use PassThroughMessageChannel for sync behavior
		var channel = new PassThroughMessageChannel();

		var emulationAdapter = new EmulationMessageAdapter(
			innerAdapter,
			channel,
			isEmulationOnly: true,
			secProvider,
			pfProvider,
			exchangeProvider)
		{
			OwnInnerAdapter = true
		};

		emulationAdapter.Settings.MatchOnTouch = true;

		// Create BasketMessageAdapter and add EmulationMessageAdapter to it
		var idGen = new IncrementalIdGenerator();
		var candleBuilderProvider = new CandleBuilderProvider(exchangeProvider);

		var cs = new AdapterConnectionState();
		var cm = new AdapterConnectionManager(cs);
		var ps = new PendingMessageState();
		var sr = new SubscriptionRoutingState();
		var pcm = new ParentChildMap();
		var or = new OrderRoutingState();

		var routingManager = new BasketRoutingManager(
			cs, cm, ps, sr, pcm, or,
			a => a, candleBuilderProvider, () => false, idGen);

		var basketAdapter = new BasketMessageAdapter(
			idGen,
			candleBuilderProvider,
			new InMemorySecurityMessageAdapterProvider(),
			new InMemoryPortfolioMessageAdapterProvider(),
			null,
			null,
			routingManager);

		basketAdapter.IgnoreExtraAdapters = true;
		basketAdapter.LatencyManager = null;
		basketAdapter.SlippageManager = null;
		basketAdapter.CommissionManager = null;

		basketAdapter.InnerAdapters.Add(emulationAdapter);
		basketAdapter.ApplyHeartbeat(emulationAdapter, false);

		// Track ALL messages at different levels to see the flow
		var atEmulation = new List<(string type, long[] ids)>();
		var atBasket = new List<(string type, long[] ids)>();
		var intoEmulation = new List<string>();

		emulationAdapter.NewOutMessageAsync += (msg, ct) =>
		{
			var ids = (msg as ISubscriptionIdMessage)?.GetSubscriptionIds() ?? [];
			Console.WriteLine($"[EmulationAdapter OUT] {msg.Type} SubIds=[{ids.Select(x => $"{x}").JoinComma()}]");

			if (msg is ExecutionMessage exec && exec.HasOrderInfo)
			{
				atEmulation.Add(($"Exec OrigTransId={exec.OriginalTransactionId}", ids));
			}
			else if (msg is SubscriptionResponseMessage resp)
			{
				Console.WriteLine($"  -> SubscriptionResponse: OrigTransId={resp.OriginalTransactionId}");
			}
			else if (msg is SubscriptionOnlineMessage online)
			{
				Console.WriteLine($"  -> SubscriptionOnline: OrigTransId={online.OriginalTransactionId}");
			}
			return default;
		};

		basketAdapter.NewOutMessageAsync += async (msg, ct) =>
		{
			// Re-process loopback messages (simulates Connector behavior)
			if (msg.IsBack())
			{
				Console.WriteLine($"[BasketAdapter BACK] {msg.Type}");
				await ((IMessageTransport)basketAdapter).SendInMessageAsync(msg, ct);
				return;
			}

			if (msg is ExecutionMessage exec && exec.HasOrderInfo)
			{
				var ids = exec.GetSubscriptionIds();
				atBasket.Add(($"Exec OrigTransId={exec.OriginalTransactionId}", ids));
				Console.WriteLine($"[BasketAdapter] Execution: OrigTransId={exec.OriginalTransactionId} SubIds=[{ids.Select(x => $"{x}").JoinComma()}]");
			}
		};

		var adapter = (IMessageAdapter)basketAdapter;

		Console.WriteLine("=== Connect ===");
		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);

		Console.WriteLine("\n=== OrderStatus subscription ===");
		await adapter.SendInMessageAsync(new OrderStatusMessage { TransactionId = 1000L, IsSubscribe = true }, CancellationToken);

		Console.WriteLine("\n=== Level1 ===");
		await adapter.SendInMessageAsync(new Level1ChangeMessage
		{
			SecurityId = security.ToSecurityId(),
			ServerTime = DateTime.UtcNow,
		}
		.TryAdd(Level1Fields.LastTradePrice, 100m)
		.TryAdd(Level1Fields.BestBidPrice, 99m)
		.TryAdd(Level1Fields.BestAskPrice, 101m), CancellationToken);

		Console.WriteLine("\n=== Register order ===");
		await adapter.SendInMessageAsync(new OrderRegisterMessage
		{
			TransactionId = 2000L,
			SecurityId = security.ToSecurityId(),
			PortfolioName = portfolio.Name,
			Side = Sides.Buy,
			Price = 100m,
			Volume = 1,
			OrderType = OrderTypes.Limit,
		}, CancellationToken);

		Console.WriteLine("\n=== Summary ===");
		Console.WriteLine($"At EmulationAdapter: {atEmulation.Count} executions");
		foreach (var (type, ids) in atEmulation)
			Console.WriteLine($"  {type} SubIds=[{ids.Select(x => $"{x}").JoinComma()}]");

		Console.WriteLine($"At BasketAdapter: {atBasket.Count} executions");
		foreach (var (type, ids) in atBasket)
			Console.WriteLine($"  {type} SubIds=[{ids.Select(x => $"{x}").JoinComma()}]");

		var emulationWithIds = atEmulation.Count(x => x.ids.Length > 0);
		var basketWithIds = atBasket.Count(x => x.ids.Length > 0);

		Console.WriteLine($"\nEmulation: {emulationWithIds}/{atEmulation.Count} with IDs");
		Console.WriteLine($"Basket: {basketWithIds}/{atBasket.Count} with IDs");

		IsTrue(emulationWithIds > 0, "Expected ExecutionMessage with IDs at EmulationAdapter output");
		IsTrue(basketWithIds > 0, "Expected ExecutionMessage with IDs at BasketAdapter output");
	}

	/// <summary>
	/// Regression test: verifies all backtest message types are routed correctly through the full adapter chain.
	/// If any message type doesn't reach the emulator or response doesn't come back - test fails immediately.
	/// </summary>
	[TestMethod]
	public async Task BacktestMessageRouting_AllMessageTypesReachEmulator()
	{
		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var exchangeProvider = new InMemoryExchangeInfoProvider();

		// Track what messages the emulator receives and sends
		var receivedByEmulator = new List<MessageTypes>();
		var sentByEmulator = new List<MessageTypes>();

		var innerAdapter = new RoutingTestAdapter(receivedByEmulator, sentByEmulator);

		var channel = new PassThroughMessageChannel();
		var emulationAdapter = new EmulationMessageAdapter(
			innerAdapter, channel, isEmulationOnly: true,
			secProvider, pfProvider, exchangeProvider)
		{
			OwnInnerAdapter = true
		};

		// Setup BasketMessageAdapter (same as real backtest)
		var idGen = new IncrementalIdGenerator();
		var candleBuilderProvider = new CandleBuilderProvider(exchangeProvider);
		var cs = new AdapterConnectionState();
		var cm = new AdapterConnectionManager(cs);
		var ps = new PendingMessageState();
		var sr = new SubscriptionRoutingState();
		var pcm = new ParentChildMap();
		var or = new OrderRoutingState();
		var routingManager = new BasketRoutingManager(cs, cm, ps, sr, pcm, or, a => a, candleBuilderProvider, () => false, idGen);

		var basket = new BasketMessageAdapter(idGen, candleBuilderProvider,
			new InMemorySecurityMessageAdapterProvider(),
			new InMemoryPortfolioMessageAdapterProvider(),
			null, null, routingManager);

		basket.IgnoreExtraAdapters = true;
		basket.LatencyManager = null;
		basket.InnerAdapters.Add(emulationAdapter);
		basket.ApplyHeartbeat(emulationAdapter, false);

		// Track what we receive back
		var receivedFromBasket = new List<MessageTypes>();
		basket.NewOutMessageAsync += async (msg, ct) =>
		{
			if (msg.IsBack())
			{
				await ((IMessageTransport)basket).SendInMessageAsync(msg, ct);
				return;
			}
			receivedFromBasket.Add(msg.Type);
		};

		var adapter = (IMessageAdapter)basket;

		// === Test all message types used in backtest ===

		// 1. Connect
		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);
		AssertReceived(receivedByEmulator, MessageTypes.Connect, "Connect must reach emulator");

		// 2. OrderStatus subscription (THE BUG WE FIXED!)
		await adapter.SendInMessageAsync(new OrderStatusMessage { TransactionId = 100, IsSubscribe = true }, CancellationToken);
		AssertReceived(receivedByEmulator, MessageTypes.OrderStatus, "OrderStatus must reach emulator for order tracking");

		// 3. PortfolioLookup
		await adapter.SendInMessageAsync(new PortfolioLookupMessage { TransactionId = 101, IsSubscribe = true }, CancellationToken);
		AssertReceived(receivedByEmulator, MessageTypes.PortfolioLookup, "PortfolioLookup must reach emulator");

		// 4. SecurityLookup
		await adapter.SendInMessageAsync(new SecurityLookupMessage { TransactionId = 102 }, CancellationToken);
		AssertReceived(receivedByEmulator, MessageTypes.SecurityLookup, "SecurityLookup must reach emulator");

		// 5. MarketData subscription (candles)
		await adapter.SendInMessageAsync(new MarketDataMessage
		{
			TransactionId = 103,
			IsSubscribe = true,
			DataType2 = TimeSpan.FromMinutes(1).TimeFrame(),
			SecurityId = security.ToSecurityId(),
		}, CancellationToken);
		AssertReceived(receivedByEmulator, MessageTypes.MarketData, "MarketData must reach emulator");

		// Note: OrderRegister goes directly to MarketEmulator inside EmulationMessageAdapter,
		// not through the inner adapter (RoutingTestAdapter). This is by design.

		// === Test responses come back ===
		AssertReceived(receivedFromBasket, MessageTypes.Connect, "Connect response must come back");
		AssertReceived(receivedFromBasket, MessageTypes.SubscriptionResponse, "SubscriptionResponse must come back");

		Console.WriteLine($"Emulator received: {receivedByEmulator.Distinct().Select(x => $"{x}").JoinCommaSpace()}");
		Console.WriteLine($"Basket returned: {receivedFromBasket.Distinct().Select(x => $"{x}").JoinCommaSpace()}");
	}

	private static void AssertReceived(List<MessageTypes> list, MessageTypes expected, string message)
	{
		if (!list.Contains(expected))
			throw new AssertFailedException($"{message}. Received: [{list.Select(x => $"{x}").JoinCommaSpace()}]");
	}

	/// <summary>
	/// Test adapter that tracks all received messages and responds appropriately.
	/// </summary>
	private sealed class RoutingTestAdapter : MessageAdapter
	{
		private readonly List<MessageTypes> _received;
		private readonly List<MessageTypes> _sent;

		public RoutingTestAdapter(List<MessageTypes> received, List<MessageTypes> sent)
			: base(new IncrementalIdGenerator())
		{
			_received = received;
			_sent = sent;

			this.AddTransactionalSupport();
			this.AddMarketDataSupport();
			this.AddSupportedMessage(MessageTypes.SecurityLookup, null);
			this.AddSupportedMessage(MessageTypes.PortfolioLookup, null);
			this.AddSupportedMessage(MessageTypes.OrderStatus, null);
			this.AddSupportedMessage(MessageTypes.MarketData, null);
			this.AddSupportedMessage(MessageTypes.OrderRegister, null);
			this.AddSupportedMessage(MessageTypes.OrderCancel, null);
			this.AddSupportedMarketDataType(DataType.Level1);
			this.AddSupportedMarketDataType(DataType.Ticks);
			this.AddSupportedMarketDataType(DataType.CandleTimeFrame);
		}

		public override bool IsAllDownloadingSupported(DataType dataType)
			=> dataType == DataType.Transactions || dataType == DataType.PositionChanges || dataType == DataType.Securities || base.IsAllDownloadingSupported(dataType);

		public override async ValueTask SendInMessageAsync(Message message, CancellationToken cancellationToken)
		{
			_received.Add(message.Type);

			// Respond to messages
			switch (message.Type)
			{
				case MessageTypes.Connect:
					await SendOut(new ConnectMessage(), cancellationToken);
					break;

				case MessageTypes.OrderStatus:
				case MessageTypes.PortfolioLookup:
				case MessageTypes.SecurityLookup:
				case MessageTypes.MarketData:
					var subscrMsg = (ISubscriptionMessage)message;
					await SendOut(subscrMsg.TransactionId.CreateSubscriptionResponse(), cancellationToken);
					await SendOut(new SubscriptionOnlineMessage { OriginalTransactionId = subscrMsg.TransactionId }, cancellationToken);
					break;

				case MessageTypes.OrderRegister:
					var regMsg = (OrderRegisterMessage)message;
					await SendOut(new ExecutionMessage
					{
						DataTypeEx = DataType.Transactions,
						SecurityId = regMsg.SecurityId,
						OriginalTransactionId = regMsg.TransactionId,
						OrderState = OrderStates.Active,
						HasOrderInfo = true,
						ServerTime = DateTime.UtcNow,
					}, cancellationToken);
					break;
			}
		}

		private async ValueTask SendOut(Message msg, CancellationToken ct)
		{
			_sent.Add(msg.Type);
			await SendOutMessageAsync(msg, ct);
		}
	}

	/// <summary>
	/// Minimal test to check if internal SubscriptionOnlineMessageAdapter processes OrderStatus correctly.
	/// Uses a simpler chain without PositionMessageAdapter.
	/// </summary>
	[TestMethod]
	public async Task InternalSubscriptionOnlineAdapter_ProcessesOrderStatus()
	{
		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var exchangeProvider = new InMemoryExchangeInfoProvider();

		var emulator = new MarketEmulator(secProvider, pfProvider, exchangeProvider, new IncrementalIdGenerator())
		{
			Settings = { MatchOnTouch = true }
		};

		// Create simplified chain like EmulationMessageAdapter (without PositionMessageAdapter):
		// ChannelMessageAdapter -> SubscriptionOnlineMessageAdapter -> MarketEmulatorAdapter -> MarketEmulator

		var emulatorAdapter = new MarketEmulatorAdapter(emulator, new IncrementalIdGenerator());
		IMessageAdapterWrapper inAdapter = new SubscriptionOnlineMessageAdapter(emulatorAdapter);

		// Use PassThroughMessageChannel for sync behavior
		var channel = new PassThroughMessageChannel();
		var outChannel = new PassThroughMessageChannel();
		inAdapter = new ChannelMessageAdapter(inAdapter, channel, outChannel);

		var outputMessages = new List<Message>();
		inAdapter.NewOutMessageAsync += (msg, ct) =>
		{
			outputMessages.Add(msg);
			var ids = (msg as ISubscriptionIdMessage)?.GetSubscriptionIds() ?? [];
			Console.WriteLine($"[OUT] {msg.Type} SubIds=[{ids.Select(x => $"{x}").JoinComma()}]");
			return default;
		};

		var adapter = (IMessageAdapter)inAdapter;

		Console.WriteLine("=== Connect ===");
		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);

		Console.WriteLine("\n=== OrderStatus ===");
		await adapter.SendInMessageAsync(new OrderStatusMessage { TransactionId = 1000L, IsSubscribe = true }, CancellationToken);

		Console.WriteLine("\n=== Level1 ===");
		await adapter.SendInMessageAsync(new Level1ChangeMessage
		{
			SecurityId = security.ToSecurityId(),
			ServerTime = DateTime.UtcNow,
		}
		.TryAdd(Level1Fields.LastTradePrice, 100m)
		.TryAdd(Level1Fields.BestBidPrice, 99m)
		.TryAdd(Level1Fields.BestAskPrice, 101m), CancellationToken);

		Console.WriteLine("\n=== OrderRegister ===");
		await adapter.SendInMessageAsync(new OrderRegisterMessage
		{
			TransactionId = 2000L,
			SecurityId = security.ToSecurityId(),
			PortfolioName = portfolio.Name,
			Side = Sides.Buy,
			Price = 100m,
			Volume = 1,
			OrderType = OrderTypes.Limit,
		}, CancellationToken);

		Console.WriteLine("\n=== Results ===");
		var execMsgs = outputMessages.OfType<ExecutionMessage>().Where(e => e.HasOrderInfo).ToList();
		Console.WriteLine($"ExecutionMessages: {execMsgs.Count}");
		foreach (var e in execMsgs)
		{
			var ids = e.GetSubscriptionIds();
			Console.WriteLine($"  OrigTransId={e.OriginalTransactionId} State={e.OrderState} SubIds=[{ids.Select(x => $"{x}").JoinComma()}]");
		}

		var execWithIds = execMsgs.Count(e => e.GetSubscriptionIds().Length > 0);
		IsTrue(execWithIds > 0, "Expected ExecutionMessage to have subscription IDs");
	}

	/// <summary>
	/// Tests that <see cref="SmaServerStopStrategy"/> completes backtesting
	/// and generates both regular and conditional (stop) orders.
	/// </summary>
	[TestMethod]
	public async Task BacktestServerStopStrategy_GeneratesStopOrders()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		var portfolio = CreateTestPortfolio();

		var secProvider = new CollectionSecurityProvider([security]);
		var pfProvider = new CollectionPortfolioProvider([portfolio]);
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryEndDate;

		await using var connector = CreateConnector(secProvider, pfProvider, storageRegistry, startTime, stopTime);

		var strategy = new SmaServerStopStrategy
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
		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(2), CancellationToken));

		if (completed != tcs.Task)
		{
			connector.Disconnect();
			Fail("Backtest did not complete in time");
		}

		IsTrue(connector.IsFinished, "Backtest should finish");

		var allOrders = strategy.Orders.ToList();
		var limitOrders = allOrders.Where(o => o.Type == OrderTypes.Limit).ToList();
		var conditionalOrders = allOrders.Where(o => o.Type == OrderTypes.Conditional).ToList();

		Console.WriteLine($"Total orders: {allOrders.Count}, Limit: {limitOrders.Count}, Conditional (stop): {conditionalOrders.Count}");
		Console.WriteLine($"MyTrades: {strategy.MyTrades.Count()}");

		IsTrue(limitOrders.Count > 0, "Expected limit orders from SMA crossover");
		IsTrue(conditionalOrders.Count > 0, "Expected conditional (stop) orders");
	}

	/// <summary>
	/// Verifies that all candles from storage reach the connector during backtesting.
	/// If this test fails, it means some candle messages are being lost in the adapter pipeline.
	/// </summary>
	[TestMethod]
	[Timeout(180_000, CooperativeCancellation = true)]
	public async Task BacktestAllCandlesDelivered()
	{
		if (SkipIfNoHistoryData()) return;

		var run = await GetFullMonthRunAsync();

		var security = CreateTestSecurity();
		var storageRegistry = GetHistoryStorage();

		var startTime = Paths.HistoryBeginDate;
		var stopTime = Paths.HistoryEndDate;

		var storageCandles = await storageRegistry
			.GetTimeFrameCandleMessageStorage(security.Id.ToSecurityId(), TimeSpan.FromMinutes(1))
			.LoadAsync(startTime, stopTime)
			.ToArrayAsync(CancellationToken);

		IsTrue(storageCandles.Length > 0, "No candles in storage");

		// A bar becomes known when it closes, so what a run of [start, stop] delivers is the bars
		// that close inside it. The storage window also holds the bar that merely opens on the
		// run's last moment - it closes a minute later, after the run is over, and a run cannot
		// report a bar it did not live to see close. Counting it as delivered is what the old
		// timestamp made look right: a finished bar handed over at its open needs nothing but its
		// open to be inside the window.
		var expected = storageCandles
			.Where(c => c.CloseTime <= stopTime)
			.Select(c => c.OpenTime)
			.ToArray();

		// The shared run replays exactly this window with the same 1m candle subscription and records
		// one entry per finished candle delivered to the connector.
		var received = run.FinishedCandleOpenTimes.ToArray();

		Console.WriteLine($"Storage candles: {storageCandles.Length}, closing inside the window: {expected.Length}, received finished candles: {received.Length}");

		IsTrue(expected.Length > 0, "No stored candle closes inside the replayed window.");

		// Every one of them exactly once: no candle lost in the adapter pipeline and none
		// duplicated. Comparing the open times rather than the counts is what keeps a loss and a
		// duplicate from cancelling each other out.
		AreEquivalent(expected, received,
			$"Every stored candle closing inside the window must be delivered exactly once. Expected: {expected.Length}, received: {received.Length}");
	}
	/// <summary>
	/// A strategy that opens only from a flat position, with market orders, over the real month.
	///
	/// This is the shape that exposed the candle-mode fill cap. Each leg sends the same volume;
	/// if the fill is limited to whatever the bar happened to trade, the two legs come back as
	/// different fractions, the position never returns to zero and the gate never opens again -
	/// two trades in a month where the crossings called for dozens. IncreaseDepthVolume is on by
	/// default, so the round trip closes and the strategy keeps working.
	/// </summary>
	[TestMethod]
	public async Task FlatGatedStrategyKeepsTradingOnCandles()
	{
		if (SkipIfNoHistoryData()) return;

		var security = CreateTestSecurity();
		security.PriceStep = 0.01m;
		var portfolio = CreateTestPortfolio();

		await using var connector = CreateConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			GetHistoryStorage(),
			Paths.HistoryBeginDate,
			Paths.HistoryEndDate);

		IsTrue(connector.EmulationAdapter.Settings.IncreaseDepthVolume, "the default is what this asserts against");

		var trades = new List<decimal>();
		connector.OwnTradeReceived += (s, t) => trades.Add(t.Trade.Volume);

		var strategy = new FlatGateStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			Volume = 1,
			CandleType = TimeSpan.FromMinutes(1).TimeFrame(),
			Long = 80,
			Short = 30,
		};

		var stopped = new TaskCompletionSource<bool>();
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromMinutes(5), CancellationToken));
		IsTrue(stopped.Task.IsCompleted, "backtest did not complete in time");

		await strategy.StopAsync(CancellationToken);

		IsTrue(strategy.Crossings > 50, $"the month has plenty of crossings, saw {strategy.Crossings}");
		IsTrue(trades.Count >= 20, $"the strategy has to keep trading, it made {trades.Count} trades over {strategy.Crossings} crossings");
		IsFalse(trades.Any(v => v != 1m), "every market order fills for the volume it asked for");
		AreEqual(0m, strategy.Position % 1m, "no fraction of a position is left behind");
	}

	/// <summary>
	/// SMA crossover that opens from flat and closes on the opposite cross, with market orders.
	/// </summary>
	private class FlatGateStrategy : Strategy
	{
		private bool? _isShortLessThenLong;

		public FlatGateStrategy()
		{
			_candleType = Param(nameof(CandleType), TimeSpan.FromMinutes(1).TimeFrame());
			_long = Param(nameof(Long), 80);
			_short = Param(nameof(Short), 30);
		}

		private readonly StrategyParam<DataType> _candleType;

		public DataType CandleType
		{
			get => _candleType.Value;
			set => _candleType.Value = value;
		}

		private readonly StrategyParam<int> _long;

		public int Long
		{
			get => _long.Value;
			set => _long.Value = value;
		}

		private readonly StrategyParam<int> _short;

		public int Short
		{
			get => _short.Value;
			set => _short.Value = value;
		}

		/// <summary>How many times the two averages crossed over the run.</summary>
		public int Crossings { get; private set; }

		protected override void OnReseted()
		{
			base.OnReseted();

			_isShortLessThenLong = null;
			Crossings = 0;
		}

		protected override void OnStarted2(DateTime time)
		{
			base.OnStarted2(time);

			SubscribeCandles(CandleType)
				.Bind(new SMA { Length = Long }, new SMA { Length = Short }, OnProcess)
				.Start();
		}

		private void OnProcess(ICandleMessage candle, decimal longValue, decimal shortValue)
		{
			if (candle.State != CandleStates.Finished)
				return;

			var isShortLessThenLong = shortValue < longValue;

			if (_isShortLessThenLong is null)
			{
				_isShortLessThenLong = isShortLessThenLong;
				return;
			}

			if (_isShortLessThenLong == isShortLessThenLong)
				return;

			_isShortLessThenLong = isShortLessThenLong;
			Crossings++;

			if (Position == 0)
			{
				if (!isShortLessThenLong)
					BuyMarket(Volume);
			}
			else if (Position > 0 && isShortLessThenLong)
				SellMarket(Volume);
		}
	}

	// Candles of two instruments, the first asked for first; buys the second at market on its first finished bar when the
	// strategy may trade.
	private sealed class TwoLegStrategy : Strategy
	{
		private readonly Lock _sync = new();
		private int _secondBars;

		public Security First { get; set; }
		public Security Second { get; set; }
		public TimeSpan TimeFrame { get; set; }
		public bool WasOnline { get; private set; }
		public Order EntryOrder { get; private set; }

		public int SecondBars
		{
			get
			{
				using (_sync.EnterScope())
					return _secondBars;
			}
		}

		protected override void OnStarted2(DateTime time)
		{
			base.OnStarted2(time);

			SubscribeCandles(TimeFrame, security: First).Start();

			SubscribeCandles(TimeFrame, security: Second)
				.Bind(candle =>
				{
					using (_sync.EnterScope())
						_secondBars++;

					WasOnline |= IsOnline;

					if (EntryOrder is null && IsFormedAndOnlineAndAllowTrading())
						EntryOrder = BuyMarket(Volume, Second);
				})
				.Start();
		}
	}

	private sealed class TapeAndOrderLogStrategy : Strategy
	{
		private int _ticks;
		private int _orderLog;

		public TapeAndOrderLogStrategy()
		{
			TickTradeReceived += (_, _) => { Interlocked.Increment(ref _ticks); };
			OrderLogReceived += (_, _) => { Interlocked.Increment(ref _orderLog); };
		}

		public int Ticks => Volatile.Read(ref _ticks);

		public int OrderLog => Volatile.Read(ref _orderLog);

		protected override void OnStarted2(DateTime time)
		{
			base.OnStarted2(time);

			Subscribe(new Subscription(DataType.Ticks, Security));
			Subscribe(new Subscription(DataType.OrderLog, Security));
		}
	}

	private sealed class BarCountingStrategy : Strategy
	{
		private int _bars;

		public TimeSpan TimeFrame { get; set; }

		public int Bars => Volatile.Read(ref _bars);

		protected override void OnStarted2(DateTime time)
		{
			base.OnStarted2(time);

			SubscribeCandles(TimeFrame).Bind(_ => { Interlocked.Increment(ref _bars); }).Start();
		}
	}

	// Two instruments, history for the second only, the run long enough for the stored bars; the connector is connected
	// before the strategy starts, as the Shell does it, and the run is started before it too when asked, as a host does that
	// starts the run first.
	private async Task<(TwoLegStrategy Strategy, bool Stopped, int Stored)> RunWithTheFirstLegMissingAsync(bool startsTheRunFirst)
	{
		var first = Helper.CreateSecurity(100);
		var second = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var timeFrame = TimeSpan.FromMinutes(5);
		var start = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
		const int stored = 12;

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		await storageRegistry
			.GetTimeFrameCandleMessageStorage(second.ToSecurityId(), timeFrame)
			.SaveAsync(CreateContiguousBars(second.ToSecurityId(), start, timeFrame, stored), CancellationToken);

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([first, second]),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			start,
			start + TimeSpan.FromTicks(timeFrame.Ticks * (stored + 1)));

		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		var strategy = new TwoLegStrategy
		{
			Connector = connector,
			Security = second,
			Portfolio = portfolio,
			Volume = 1,
			First = first,
			Second = second,
			TimeFrame = timeFrame,
			WaitRulesOnStop = false,
		};

		connector.Connect();
		strategy.Reset();

		if (startsTheRunFirst)
		{
			await connector.StartAsync(CancellationToken);
			await strategy.StartAsync(CancellationToken);
		}
		else
		{
			await strategy.StartAsync(CancellationToken);
			await connector.StartAsync(CancellationToken);
		}

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(15), CancellationToken));

		if (completed != stopped.Task)
			connector.Disconnect();

		return (strategy, completed == stopped.Task, stored);
	}

	/// <summary>
	/// A pair whose first leg has no history: that subscription is refused, and the run goes on with the second leg's
	/// history, which it holds whole - whether the strategy asks for its data before the run starts or after it, as a host
	/// does that starts the run first.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	[DataRow(false)]
	[DataRow(true)]
	public async Task ARunThatLosesItsFirstLegStillReplaysTheSecond(bool startsTheRunFirst)
	{
		var (strategy, stopped, stored) = await RunWithTheFirstLegMissingAsync(startsTheRunFirst);

		IsTrue(stopped, "The run did not reach its stop date in time.");
		IsTrue(strategy.SecondBars >= stored - 1, $"{strategy.SecondBars} bars of the second leg replayed of the {stored} stored.");
	}

	/// <summary>
	/// The refused leg will never come online and must not keep the strategy offline: on the leg it has, the strategy
	/// trades.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task ALegThatIsRefusedDoesNotKeepTheStrategyOffline()
	{
		var (strategy, stopped, _) = await RunWithTheFirstLegMissingAsync(false);

		IsTrue(stopped, "The run did not reach its stop date in time.");
		IsTrue(strategy.WasOnline, "The strategy never went online on the leg it has.");
		IsNotNull(strategy.EntryOrder, "The strategy sent no order on the leg it has.");
	}

	/// <summary>
	/// A strategy subscribes to the tape and the order log as it starts, before its run is connected, as the Designer and
	/// the optimizer start one: both reach the history before the replay moves, so neither loses its first rows. The
	/// default channels order the messages by their threads, hence the runs in a row.
	/// </summary>
	[TestMethod]
	[Timeout(300_000, CooperativeCancellation = true)]
	public async Task SubscriptionsMadeAsTheStrategyStartsGetTheRunFromItsStart()
	{
		const int rows = 30;

		for (var run = 1; run <= 10; run++)
		{
			var (ticks, orderLog) = await RunTapeAndOrderLogAsync(rows);

			AreEqual(rows, ticks, $"ticks replayed in run {run}");
			AreEqual(rows, orderLog, $"order log rows replayed in run {run}");
		}
	}

	// Ticks on the minute and order log rows on the half minute of one morning, a strategy that subscribes to both as it
	// starts, and the run connected after it, over the default message channels.
	private async Task<(int Ticks, int OrderLog)> RunTapeAndOrderLogAsync(int rows)
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var secId = security.ToSecurityId();
		var day = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
		var start = day.AddHours(10);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		await storageRegistry.GetTickMessageStorage(secId).SaveAsync([.. Enumerable.Range(0, rows).Select(i => new ExecutionMessage
		{
			DataTypeEx = DataType.Ticks,
			SecurityId = secId,
			ServerTime = start.AddMinutes(i),
			TradeId = i + 1,
			TradePrice = 100 + i * 0.01m,
			TradeVolume = 1,
		})], CancellationToken);

		await storageRegistry.GetOrderLogMessageStorage(secId).SaveAsync([.. Enumerable.Range(0, rows).Select(i => new ExecutionMessage
		{
			DataTypeEx = DataType.OrderLog,
			SecurityId = secId,
			ServerTime = start.AddMinutes(i).AddSeconds(30),
			OrderId = i + 1,
			TransactionId = i + 1,
			OrderPrice = 100 + i * 0.01m,
			OrderVolume = 2,
			Balance = 2,
			Side = i % 2 == 0 ? Sides.Buy : Sides.Sell,
			OrderState = OrderStates.Active,
			OrderType = OrderTypes.Limit,
		})], CancellationToken);

		await using var connector = CreateConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			day,
			day.AddDays(1));

		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		var strategy = new TapeAndOrderLogStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			WaitRulesOnStop = false,
		};

		strategy.Reset();
		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(20), CancellationToken));

		if (completed != stopped.Task)
			connector.Disconnect();

		IsTrue(completed == stopped.Task, "The run did not reach its stop date in time.");

		return (strategy.Ticks, strategy.OrderLog);
	}

	/// <summary>
	/// A host that starts the run before the strategy finds the run waiting for it: with no market data asked for yet the
	/// run does not end, and the strategy gets the history from the run's start.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task AStrategyStartedAfterTheRunGetsItsHistoryFromTheStart()
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var secId = security.ToSecurityId();
		var timeFrame = TimeSpan.FromMinutes(5);
		var start = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
		const int stored = 12;

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		await storageRegistry
			.GetTimeFrameCandleMessageStorage(secId, timeFrame)
			.SaveAsync(CreateContiguousBars(secId, start, timeFrame, stored), CancellationToken);

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			start,
			start + TimeSpan.FromTicks(timeFrame.Ticks * (stored + 1)));

		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		var strategy = new BarCountingStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			TimeFrame = timeFrame,
			WaitRulesOnStop = false,
		};

		connector.Connect();
		await connector.StartAsync(CancellationToken);

		strategy.Reset();
		await strategy.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(15), CancellationToken));

		if (completed != stopped.Task)
			connector.Disconnect();

		IsTrue(completed == stopped.Task, "The run did not reach its stop date in time.");
		IsTrue(strategy.Bars >= stored - 1, $"{strategy.Bars} bars replayed of the {stored} stored.");
	}

	/// <summary>
	/// History that ends before the run's stop date: the run still ends at its stop date, and its progress says it went
	/// the whole way.
	/// </summary>
	[TestMethod]
	[Timeout(120_000, CooperativeCancellation = true)]
	public async Task ARunWhoseHistoryEndsBeforeItsStopReportsFullProgress()
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var secId = security.ToSecurityId();
		var timeFrame = TimeSpan.FromMinutes(1);
		var start = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		await storageRegistry
			.GetTimeFrameCandleMessageStorage(secId, timeFrame)
			.SaveAsync(CreateContiguousBars(secId, start, timeFrame, 2 * 24 * 60), CancellationToken);

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			start,
			start.AddDays(10));

		var sync = new Lock();
		var progress = new List<int>();
		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.ProgressChanged += step =>
		{
			using (sync.EnterScope())
				progress.Add(step);
		};

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		connector.Connect();
		connector.Subscribe(new(timeFrame.TimeFrame(), security));
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(60), CancellationToken));

		if (completed != stopped.Task)
			connector.Disconnect();

		IsTrue(completed == stopped.Task, "The run did not reach its stop date in time.");

		int[] steps;

		using (sync.EnterScope())
			steps = [.. progress];

		AreEqual(100, steps.DefaultIfEmpty().Max(), "the progress the run reported last");
	}

	/// <summary>
	/// History with a day missing in the middle that ends before the run's stop: the run's clock walks through the missing
	/// day and on to the stop, so what a strategy does by the clock - a timer, a rule at an hour - happens there as well.
	/// </summary>
	[TestMethod]
	[Timeout(120_000, CooperativeCancellation = true)]
	public async Task TheClockOfARunWalksThroughDaysWithoutHistoryToItsStop()
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var secId = security.ToSecurityId();
		var timeFrame = TimeSpan.FromMinutes(1);
		var start = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());
		var storage = storageRegistry.GetTimeFrameCandleMessageStorage(secId, timeFrame);

		await storage.SaveAsync(CreateContiguousBars(secId, start, timeFrame, 24 * 60), CancellationToken);
		await storage.SaveAsync(CreateContiguousBars(secId, start.AddDays(2), timeFrame, 24 * 60), CancellationToken);

		var stop = start.AddDays(5);

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			start,
			stop);

		var sync = new Lock();
		var times = new List<DateTime>();
		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.CurrentTimeChanged += _ =>
		{
			using (sync.EnterScope())
				times.Add(connector.CurrentTime);
		};

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		connector.Connect();
		connector.Subscribe(new(timeFrame.TimeFrame(), security));
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(60), CancellationToken));

		if (completed != stopped.Task)
			connector.Disconnect();

		IsTrue(completed == stopped.Task, "The run did not reach its stop date in time.");

		DateTime[] seen;

		using (sync.EnterScope())
			seen = [.. times];

		IsTrue(seen.Any(t => t.Date == start.AddDays(1)), "The clock jumped over the day without history.");
		IsTrue(seen.Max() >= stop.AddDays(-1), $"The clock stopped at {seen.Max():u}, short of the run's stop {stop:u}.");
	}

	/// <summary>
	/// The progress of a run is how far its clock has got: when the clock crosses days without history in a few long
	/// steps, the progress keeps up with it rather than adding one per step.
	/// </summary>
	[TestMethod]
	[Timeout(120_000, CooperativeCancellation = true)]
	public async Task TheProgressOfARunKeepsUpWithItsClockAcrossDaysWithoutHistory()
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var secId = security.ToSecurityId();
		var timeFrame = TimeSpan.FromMinutes(1);
		var start = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
		var stop = start.AddDays(10);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());
		var storage = storageRegistry.GetTimeFrameCandleMessageStorage(secId, timeFrame);

		await storage.SaveAsync(CreateContiguousBars(secId, start, timeFrame, 24 * 60), CancellationToken);
		await storage.SaveAsync(CreateContiguousBars(secId, start.AddDays(8), timeFrame, 24 * 60), CancellationToken);

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			start,
			stop);

		var sync = new Lock();
		var reports = new List<(int Step, DateTime Time)>();
		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.ProgressChanged += step =>
		{
			using (sync.EnterScope())
				reports.Add((step, connector.CurrentTime));
		};

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		connector.Connect();
		connector.Subscribe(new(timeFrame.TimeFrame(), security));
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(60), CancellationToken));

		if (completed != stopped.Task)
			connector.Disconnect();

		IsTrue(completed == stopped.Task, "The run did not reach its stop date in time.");

		(int Step, DateTime Time)[] seen;

		using (sync.EnterScope())
			seen = [.. reports];

		// The bars of the ninth day come after the gap: by then the clock is past four fifths of the run.
		var afterGap = seen.Where(r => r.Time >= start.AddDays(8).AddHours(12)).ToArray();

		IsTrue(afterGap.Length > 0, "No progress was reported after the days without history.");
		IsTrue(afterGap[0].Step >= 80, $"At {afterGap[0].Time:u}, past four fifths of the run, the progress said {afterGap[0].Step}.");
	}

	/// <summary>
	/// A run disconnected halfway did not go the whole way, and its progress does not say it did: the optimizer goes by
	/// it to stop the strategy of an iteration it cancels.
	/// </summary>
	[TestMethod]
	[Timeout(120_000, CooperativeCancellation = true)]
	public async Task ARunDisconnectedHalfwayDoesNotReportFullProgress()
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var secId = security.ToSecurityId();
		var timeFrame = TimeSpan.FromMinutes(1);
		var start = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		await storageRegistry
			.GetTimeFrameCandleMessageStorage(secId, timeFrame)
			.SaveAsync(CreateContiguousBars(secId, start, timeFrame, 4 * 24 * 60), CancellationToken);

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			start,
			start.AddDays(4));

		var sync = new Lock();
		var progress = new List<int>();
		var disconnected = 0;
		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.ProgressChanged += step =>
		{
			using (sync.EnterScope())
				progress.Add(step);

			if (step >= 10 && Interlocked.Exchange(ref disconnected, 1) == 0)
				connector.Disconnect();
		};

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		connector.Connect();
		connector.Subscribe(new(timeFrame.TimeFrame(), security));
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(60), CancellationToken));

		if (completed != stopped.Task)
			connector.Disconnect();

		IsTrue(completed == stopped.Task, "The run did not stop after it was disconnected.");
		AreEqual(1, disconnected, "The run never got a tenth of the way to be disconnected.");

		int[] steps;

		using (sync.EnterScope())
			steps = [.. progress];

		IsTrue(steps.Max() < 100, $"A run disconnected at a tenth of the way reported {steps.Max()} % progress.");
	}

	/// <summary>
	/// Five-minute candles for the run's day are built from the one-minute candles stored for it, though five-minute
	/// candles of another week are stored too: what is stored outside the run does not stand in for what is inside it.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	[DataRow(false)]
	[DataRow(true)]
	public async Task ASeriesStoredOnlyOutsideTheRunIsBuiltFromWhatTheRunHas(bool anotherWeekStored)
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var secId = security.ToSecurityId();
		var start = new DateTime(2026, 1, 12, 0, 0, 0, DateTimeKind.Utc);
		var minute = TimeSpan.FromMinutes(1);
		var five = TimeSpan.FromMinutes(5);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		await storageRegistry.GetTimeFrameCandleMessageStorage(secId, minute)
			.SaveAsync(CreateContiguousBars(secId, start, minute, 120), CancellationToken);

		if (anotherWeekStored)
		{
			await storageRegistry.GetTimeFrameCandleMessageStorage(secId, five)
				.SaveAsync(CreateContiguousBars(secId, start.AddDays(-7), five, 12), CancellationToken);
		}

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			start,
			start.AddHours(3));

		var sync = new Lock();
		var finished = 0;
		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.CandleReceived += (_, candle) =>
		{
			if (candle.State == CandleStates.Finished)
			{
				using (sync.EnterScope())
					finished++;
			}
		};

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		connector.Connect();
		connector.Subscribe(new(five.TimeFrame(), security));
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(30), CancellationToken));

		if (completed != stopped.Task)
			connector.Disconnect();

		IsTrue(completed == stopped.Task, "The run did not reach its stop date in time.");

		using (sync.EnterScope())
			IsTrue(finished >= 20, $"{finished} five-minute candles of the two hours of one-minute candles stored.");
	}

	// Candles of two instruments; buys the traded one, at market or with a limit, on the first finished bar of the watched
	// one that opens on each day and, when asked to, on every finished bar of its own. Keeps each order by what prompted it.
	private sealed class DailyEntryStrategy : Strategy
	{
		private readonly Lock _sync = new();
		private readonly Dictionary<DateTime, Order> _onDays = [];
		private readonly Dictionary<DateTime, Order> _onBars = [];

		public Security Watched { get; set; }
		public Security Traded { get; set; }
		public TimeSpan WatchedTimeFrame { get; set; }
		public TimeSpan TradedTimeFrame { get; set; }
		public bool IsBuyingOnTradedBars { get; set; }
		public OrderTypes EntryType { get; set; } = OrderTypes.Market;
		public decimal EntryPrice { get; set; }

		// The order sent on the first finished bar of the watched instrument that opened on the day.
		public Order EntryOnDay(DateTime day)
		{
			using (_sync.EnterScope())
				return _onDays.TryGetValue(day.Date, out var order) ? order : null;
		}

		// The order sent on the finished bar of the traded instrument that opened at the time.
		public Order EntryOnBar(DateTime openTime)
		{
			using (_sync.EnterScope())
				return _onBars.TryGetValue(openTime, out var order) ? order : null;
		}

		protected override void OnStarted2(DateTime time)
		{
			base.OnStarted2(time);

			SubscribeCandles(TradedTimeFrame, security: Traded)
				.Bind(candle =>
				{
					if (IsBuyingOnTradedBars)
						SendEntry(_onBars, candle.OpenTime);
				})
				.Start();

			SubscribeCandles(WatchedTimeFrame, security: Watched)
				.Bind(candle => SendEntry(_onDays, candle.OpenTime.Date))
				.Start();
		}

		private void SendEntry(Dictionary<DateTime, Order> orders, DateTime key)
		{
			using (_sync.EnterScope())
			{
				if (!orders.TryAdd(key, null))
					return;
			}

			var order = EntryType == OrderTypes.Market
				? BuyMarket(Volume, Traded)
				: BuyLimit(EntryPrice, Volume, Traded);

			using (_sync.EnterScope())
				orders[key] = order;
		}
	}

	// Contiguous bars of the time frame from each of the starts.
	private async Task SaveBarsAsync(IStorageRegistry storageRegistry, Security security, TimeSpan timeFrame, int count, params DateTime[] starts)
	{
		var secId = security.ToSecurityId();
		var storage = storageRegistry.GetTimeFrameCandleMessageStorage(secId, timeFrame);

		foreach (var start in starts)
			await storage.SaveAsync(CreateContiguousBars(secId, start, timeFrame, count), CancellationToken);
	}

	// Replays the stored candles from the first day to noon of the last, the strategy started before the connector is
	// connected, as the Designer does; tells whether the run reached its stop and which orders the emulator refused.
	private async Task<(bool Stopped, Order[] Refused)> RunEntriesAsync(DailyEntryStrategy strategy, IStorageRegistry storageRegistry, DateTime firstDay, DateTime lastDay)
	{
		var portfolio = Helper.CreatePortfolio();

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([strategy.Watched, strategy.Traded]),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			firstDay,
			lastDay.AddHours(12));

		var sync = new Lock();
		var refused = new List<Order>();
		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.OrderRegisterFailReceived += (_, fail) =>
		{
			using (sync.EnterScope())
				refused.Add(fail.Order);
		};

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		strategy.Connector = connector;
		strategy.Security = strategy.Watched;
		strategy.Portfolio = portfolio;
		strategy.Volume = 1;
		strategy.WaitRulesOnStop = false;

		strategy.Reset();
		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(15), CancellationToken));

		if (completed != stopped.Task)
			connector.Disconnect();

		using (sync.EnterScope())
			return (completed == stopped.Task, [.. refused]);
	}

	/// <summary>
	/// An instrument whose history ends before the run's has no market once it has: a market order on it does not fill in
	/// full at the last price it had, a day old, but fails as it does on an empty book.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task AMarketOrderOnAnInstrumentWhoseHistoryEndedFindsNoPrice()
	{
		var watched = Helper.CreateSecurity(100);
		var traded = Helper.CreateSecurity(100);
		var firstDay = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
		var secondDay = firstDay.AddDays(1);
		var timeFrame = TimeSpan.FromMinutes(5);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		await SaveBarsAsync(storageRegistry, watched, timeFrame, 12, firstDay.AddHours(10), secondDay.AddHours(10));
		await SaveBarsAsync(storageRegistry, traded, timeFrame, 12, firstDay.AddHours(10));

		var strategy = new DailyEntryStrategy
		{
			Watched = watched,
			Traded = traded,
			WatchedTimeFrame = timeFrame,
			TradedTimeFrame = timeFrame,
		};

		var (stopped, refused) = await RunEntriesAsync(strategy, storageRegistry, firstDay, secondDay);

		IsTrue(stopped, "The run did not reach its stop date in time.");

		var onFirstDay = strategy.EntryOnDay(firstDay);

		IsNotNull(onFirstDay, "The strategy sent no order on the first day.");
		IsTrue(strategy.MyTrades.Any(t => t.Order == onFirstDay), $"The instrument has history on the first day, and the order sent then did not trade: {onFirstDay.State}.");

		var onSecondDay = strategy.EntryOnDay(secondDay);

		IsNotNull(onSecondDay, "The strategy sent no order on the second day.");

		var stale = strategy.MyTrades.Where(t => t.Order == onSecondDay).ToArray();

		IsTrue(stale.Length == 0,
			$"The instrument's history ended with the first day, and the order sent on the second traded {stale.Sum(t => t.Trade.Volume)} " +
			$"at {stale.Select(t => t.Trade.Price.ToString()).JoinCommaSpace()}.");
		AreEqual(OrderStates.Failed, onSecondDay.State, "a market order finds no price on an empty book");
		IsTrue(refused.Contains(onSecondDay), "the emulator refuses the order");
	}

	/// <summary>
	/// A limit order on an instrument whose history ended is taken and waits: there is nothing to trade it with, whatever price
	/// it names.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task ALimitOrderOnAnInstrumentWhoseHistoryEndedWaits()
	{
		var watched = Helper.CreateSecurity(100);
		var traded = Helper.CreateSecurity(100);
		var firstDay = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
		var secondDay = firstDay.AddDays(1);
		var timeFrame = TimeSpan.FromMinutes(5);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		await SaveBarsAsync(storageRegistry, watched, timeFrame, 12, firstDay.AddHours(10), secondDay.AddHours(10));
		await SaveBarsAsync(storageRegistry, traded, timeFrame, 12, firstDay.AddHours(10));

		var strategy = new DailyEntryStrategy
		{
			Watched = watched,
			Traded = traded,
			WatchedTimeFrame = timeFrame,
			TradedTimeFrame = timeFrame,
			EntryType = OrderTypes.Limit,
			EntryPrice = 150m,
		};

		var (stopped, refused) = await RunEntriesAsync(strategy, storageRegistry, firstDay, secondDay);

		IsTrue(stopped, "The run did not reach its stop date in time.");

		var onFirstDay = strategy.EntryOnDay(firstDay);

		IsNotNull(onFirstDay, "The strategy sent no order on the first day.");
		IsTrue(strategy.MyTrades.Any(t => t.Order == onFirstDay), $"A limit above the market trades while the instrument has history, and the one sent on the first day did not: {onFirstDay.State}.");

		var onSecondDay = strategy.EntryOnDay(secondDay);

		IsNotNull(onSecondDay, "The strategy sent no order on the second day.");

		var stale = strategy.MyTrades.Where(t => t.Order == onSecondDay).ToArray();

		IsTrue(stale.Length == 0, $"The instrument's history ended with the first day, and the limit sent on the second traded at {stale.Select(t => t.Trade.Price.ToString()).JoinCommaSpace()}.");
		AreEqual(OrderStates.Active, onSecondDay.State, "the order is taken and waits");
		IsFalse(refused.Contains(onSecondDay), "nothing about the order is wrong, so it is not refused");
	}

	/// <summary>
	/// A daily series has a market between its own bars - the day after a bar the instrument trades at that bar's close, and an
	/// order sent on its last bar trades at that bar's prices - and none before its first bar is known or once its last has
	/// been handed over.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task ADailySeriesHasAMarketBetweenItsBarsAndNoneAfterItsLast()
	{
		var watched = Helper.CreateSecurity(100);
		var traded = Helper.CreateSecurity(100);
		var firstDay = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
		var fiveMinutes = TimeSpan.FromMinutes(5);
		var oneDay = TimeSpan.FromDays(1);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		await SaveBarsAsync(storageRegistry, watched, fiveMinutes, 12, firstDay.AddHours(10), firstDay.AddDays(1).AddHours(10), firstDay.AddDays(2).AddHours(10));
		await SaveBarsAsync(storageRegistry, traded, oneDay, 2, firstDay);

		var strategy = new DailyEntryStrategy
		{
			Watched = watched,
			Traded = traded,
			WatchedTimeFrame = fiveMinutes,
			TradedTimeFrame = oneDay,
			IsBuyingOnTradedBars = true,
		};

		var (stopped, refused) = await RunEntriesAsync(strategy, storageRegistry, firstDay, firstDay.AddDays(2));

		IsTrue(stopped, "The run did not reach its stop date in time.");

		bool HasTraded(Order order) => strategy.MyTrades.Any(t => t.Order == order);

		var beforeTheFirst = strategy.EntryOnDay(firstDay);

		IsNotNull(beforeTheFirst, "The strategy sent no order on the first day.");
		IsFalse(HasTraded(beforeTheFirst), "the first daily bar is not known before it closes: on its own day the instrument has no market yet");

		var onTheFirst = strategy.EntryOnBar(firstDay);

		IsNotNull(onTheFirst, "The first daily bar was not handed over.");
		IsTrue(HasTraded(onTheFirst), "an order sent on a daily bar trades at its prices");

		var betweenBars = strategy.EntryOnDay(firstDay.AddDays(1));

		IsNotNull(betweenBars, "The strategy sent no order on the second day.");
		IsTrue(HasTraded(betweenBars), "the day after a bar the instrument trades at that bar's close: a series is not stale between its own bars");

		var onTheLast = strategy.EntryOnBar(firstDay.AddDays(1));

		IsNotNull(onTheLast, "The last daily bar was not handed over.");
		IsTrue(HasTraded(onTheLast), "an order sent on the last bar of a series trades at that bar's prices");

		var afterTheLast = strategy.EntryOnDay(firstDay.AddDays(2));

		IsNotNull(afterTheLast, "The strategy sent no order on the third day.");
		IsFalse(HasTraded(afterTheLast), "the series ended with its second bar: on the third day the instrument has no market");
		IsTrue(refused.Contains(afterTheLast), "a market order finds no price on an empty book");
	}

	/// <summary>
	/// A series that pauses for a day and goes on is not over: on the day it has nothing the instrument trades at the last price
	/// it had, as between any two of its bars.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task AnInstrumentWhoseHistoryPausesForADayKeepsItsMarket()
	{
		var watched = Helper.CreateSecurity(100);
		var traded = Helper.CreateSecurity(100);
		var firstDay = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
		var timeFrame = TimeSpan.FromMinutes(5);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		await SaveBarsAsync(storageRegistry, watched, timeFrame, 12, firstDay.AddHours(10), firstDay.AddDays(1).AddHours(10), firstDay.AddDays(2).AddHours(10));
		await SaveBarsAsync(storageRegistry, traded, timeFrame, 12, firstDay.AddHours(10), firstDay.AddDays(2).AddHours(10));

		var strategy = new DailyEntryStrategy
		{
			Watched = watched,
			Traded = traded,
			WatchedTimeFrame = timeFrame,
			TradedTimeFrame = timeFrame,
		};

		var (stopped, _) = await RunEntriesAsync(strategy, storageRegistry, firstDay, firstDay.AddDays(2));

		IsTrue(stopped, "The run did not reach its stop date in time.");

		foreach (var day in new[] { firstDay, firstDay.AddDays(1), firstDay.AddDays(2) })
		{
			var entry = strategy.EntryOnDay(day);

			IsNotNull(entry, $"The strategy sent no order on {day:yyyy-MM-dd}.");
			IsTrue(strategy.MyTrades.Any(t => t.Order == entry), $"The order sent on {day:yyyy-MM-dd} did not trade: {entry.State}.");
		}
	}

	/// <summary>
	/// The market clock reaches a strategy as time messages, as a live connector's timer brings it: a strategy refreshes its
	/// unrealized profit and checks its time rules on them. In a replay the clock is the emulator's, handed over with every bar
	/// it releases.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task TheReplayClockReachesTheConnectorWithEveryBarItReleases()
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var secId = security.ToSecurityId();
		var timeFrame = TimeSpan.FromMinutes(5);
		var start = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
		const int stored = 12;

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());

		await storageRegistry
			.GetTimeFrameCandleMessageStorage(secId, timeFrame)
			.SaveAsync(CreateContiguousBars(secId, start, timeFrame, stored), CancellationToken);

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			start,
			start + TimeSpan.FromTicks(timeFrame.Ticks * (stored + 1)));

		var sync = new Lock();
		var clock = new List<DateTime>();
		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.NewOutMessageAsync += (message, _) =>
		{
			if (message is TimeMessage)
			{
				using (sync.EnterScope())
					clock.Add(message.LocalTime);
			}

			return default;
		};

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		connector.Connect();
		connector.Subscribe(new(timeFrame.TimeFrame(), security));
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(30), CancellationToken));

		if (completed != stopped.Task)
			connector.Disconnect();

		IsTrue(completed == stopped.Task, "The run did not reach its stop date in time.");

		DateTime[] seen;

		using (sync.EnterScope())
			seen = [.. clock];

		// The bars the data itself carried the run past: each closes where the next one opens.
		var missing = Enumerable.Range(1, stored - 1)
			.Select(i => start + TimeSpan.FromTicks(timeFrame.Ticks * i))
			.Except(seen)
			.ToArray();

		IsTrue(missing.Length == 0,
			$"{missing.Length} bar close(s) the connector was not told the time of: {missing.Select(t => $"{t:HH:mm}").JoinCommaSpace()}");
	}

	// Hourly candles, and a timer that goes off every hour of the strategy's clock and notes the moment and the state the run
	// was in.
	private sealed class HourlyTimerStrategy : Strategy
	{
		private readonly Lock _sync = new();
		private readonly List<(DateTime Time, ChannelStates State)> _alarms = [];

		public (DateTime Time, ChannelStates State)[] Alarms
		{
			get
			{
				using (_sync.EnterScope())
					return [.. _alarms];
			}
		}

		protected override void OnStarted2(DateTime time)
		{
			base.OnStarted2(time);

			SubscribeCandles(TimeSpan.FromHours(1)).Start();

			CreateTimer(TimeSpan.FromHours(1), () =>
			{
				using (_sync.EnterScope())
					_alarms.Add((CurrentTime, ((HistoryEmulationConnector)Connector).State));
			}).Start();
		}
	}

	/// <summary>
	/// A weekend the history skips is walked at the pace the run keeps with data, so a strategy's hourly timer goes off through
	/// it; after the last bar the clock walks on to the run's stop and reaches it while the run is still going.
	/// </summary>
	[TestMethod]
	[Timeout(60_000, CooperativeCancellation = true)]
	public async Task AStrategyTimerGoesOffThroughDaysWithoutHistoryAndAtTheStop()
	{
		var security = Helper.CreateSecurity(100);
		var portfolio = Helper.CreatePortfolio();
		var secId = security.ToSecurityId();
		var hour = TimeSpan.FromHours(1);
		var friday = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
		var saturday = friday.AddDays(1);
		var monday = friday.AddDays(3);
		var stop = monday.AddDays(2);

		var fs = Helper.MemorySystem;
		var storageRegistry = fs.GetStorage(fs.GetSubTemp());
		var storage = storageRegistry.GetTimeFrameCandleMessageStorage(secId, hour);

		await storage.SaveAsync(CreateContiguousBars(secId, friday, hour, 24), CancellationToken);
		await storage.SaveAsync(CreateContiguousBars(secId, monday, hour, 24), CancellationToken);

		await using var connector = CreateDeterministicConnector(
			new CollectionSecurityProvider([security]),
			new CollectionPortfolioProvider([portfolio]),
			storageRegistry,
			friday,
			stop);

		var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				stopped.TrySetResult(true);
		};

		var strategy = new HourlyTimerStrategy
		{
			Connector = connector,
			Security = security,
			Portfolio = portfolio,
			WaitRulesOnStop = false,
		};

		strategy.Reset();
		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);

		var completed = await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(30), CancellationToken));

		if (completed != stopped.Task)
			connector.Disconnect();

		IsTrue(completed == stopped.Task, "The run did not reach its stop date in time.");

		var alarms = strategy.Alarms;

		var silent = Enumerable.Range(1, 47)
			.Select(i => saturday.AddHours(i))
			.Except(alarms.Select(a => a.Time))
			.ToArray();

		IsTrue(silent.Length == 0,
			$"{silent.Length} hour(s) of the weekend passed without the hourly timer, the first {silent.FirstOrDefault():ddd HH:mm}; " +
			$"it went off at {alarms.Select(a => $"{a.Time:ddd HH:mm:ss}").JoinCommaSpace()}");

		IsTrue(alarms.Any(a => a.Time == stop && a.State == ChannelStates.Started),
			$"The run's clock did not reach its stop {stop:ddd HH:mm} while the run was going; after Monday the timer went off at " +
			alarms.Where(a => a.Time >= monday).Select(a => $"{a.Time:ddd HH:mm:ss} {a.State}").JoinCommaSpace());
	}
}
