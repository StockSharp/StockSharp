namespace StockSharp.Tests;

using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;

using StockSharp.Algo.Strategies.Optimization;
using StockSharp.Designer;

[TestClass, TestCategory("Performance"), DoNotParallelize]
public class EmulationPerformanceTests : BaseTestClass
{
	private static readonly DateTime _start = new(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);
	private static readonly TimeSpan _frame = TimeSpan.FromMinutes(1);
	private static readonly bool _full = Environment.GetEnvironmentVariable("STOCKSHARP_PERF") == "1";

	private sealed record Measurement(string Name, int Items, int Repeats, double PerSecond, double BytesPerItem, long PeakMiB);

	private async Task MeasureAsync(string name, int items, int maxBytesPerItem, Func<Task> run)
	{
		var repeats = _full ? 5 : 1;
		var rates = new double[repeats];
		var allocations = new double[repeats];
		long peak = 0;

		void Sample(object _)
		{
			var current = Environment.WorkingSet;
			if (current > Volatile.Read(ref peak))
				Interlocked.Exchange(ref peak, current);
		}

		if (_full)
			await run();

		for (var i = 0; i < repeats; i++)
		{
			// A replay moves between workers. A thread-local allocation counter misses most of it.
			if (_full)
				GC.Collect();

			await using var sampler = _full ? new Timer(Sample, null, 0, 25) : null;
			var before = GC.GetTotalAllocatedBytes(true);
			var start = Stopwatch.GetTimestamp();
			await run();
			var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
			allocations[i] = (GC.GetTotalAllocatedBytes(true) - before) / (double)items;
			rates[i] = items / seconds;
		}

		Sample(null);
		var result = new Measurement(name, items, repeats, rates.Order().ElementAt(repeats / 2),
			allocations.Order().ElementAt(repeats / 2), peak / (1024 * 1024));
		TestContext.WriteLine("PERF " + JsonSerializer.Serialize(result));

		// The short CI run has no machine-specific timing reference. Catch large allocation regressions there too.
		IsTrue(result.BytesPerItem <= maxBytesPerItem, $"{name} allocated {result.BytesPerItem:F1} bytes/item, limit {maxBytesPerItem}.");

		var baseline = Environment.GetEnvironmentVariable("STOCKSHARP_PERF_BASELINE");
		if (string.IsNullOrEmpty(baseline))
			return;

		IsTrue(_full, "Use STOCKSHARP_PERF=1 for comparisons.");
		var previous = XDocument.Load(baseline).Descendants()
			.Where(e => e.Name.LocalName == "StdOut")
			.SelectMany(e => e.Value.Split('\n', StringSplitOptions.TrimEntries))
			.Where(line => line.StartsWith("PERF ", StringComparison.Ordinal))
			.Select(line => JsonSerializer.Deserialize<Measurement>(line[5..]))
			.Single(m => m.Name == name);
		AreEqual(previous.Items, items);
		AreEqual(previous.Repeats, repeats);
		IsTrue(result.PerSecond >= previous.PerSecond * 0.9, $"{name} throughput dropped from {previous.PerSecond:F1} to {result.PerSecond:F1}/s.");
		IsTrue(result.BytesPerItem <= previous.BytesPerItem * 1.1, $"{name} allocations grew from {previous.BytesPerItem:F1} to {result.BytesPerItem:F1} bytes/item.");
	}

	[TestMethod, Timeout(240_000, CooperativeCancellation = true)]
	[DataRow(MessageTypes.Execution)]
	[DataRow(MessageTypes.CandleTimeFrame)]
	[DataRow(MessageTypes.QuoteChange)]
	public async Task ReplayMessages(MessageTypes type)
	{
		var security = Helper.CreateSecurity(100);
		var id = security.ToSecurityId();
		var (dataType, count, budget) = type switch
		{
			MessageTypes.Execution => (DataType.Ticks, _full ? 1_000_000 : 10_000, 6 * 1024),
			MessageTypes.CandleTimeFrame => (_frame.TimeFrame(), _full ? 100_000 : 1_000, 24 * 1024),
			MessageTypes.QuoteChange => (DataType.MarketDepth, _full ? 100_000 : 1_000, 8 * 1024),
			_ => throw new ArgumentOutOfRangeException(nameof(type)),
		};

		await MeasureAsync(type.ToString(), count, budget, async () =>
		{
			using IMarketEmulator emulator = new MarketEmulator(new CollectionSecurityProvider([security]),
				new CollectionPortfolioProvider([Portfolio.CreateSimulator()]), new InMemoryExchangeInfoProvider(), new IncrementalIdGenerator());
			var received = 0;
			emulator.NewOutMessageAsync += (message, _) =>
			{
				if (message is ErrorMessage error)
					throw error.Error;
				if (message.Type == type)
					received++;
				return default;
			};

			await emulator.SendInMessageAsync(new MarketDataMessage
			{
				SecurityId = id, DataType2 = dataType, IsSubscribe = true, TransactionId = 1, LocalTime = _start, IsFinishedOnly = true,
			}, CancellationToken);

			for (var i = 0; i < count; i++)
			{
				var time = _start.AddMilliseconds(i);
				var price = 100m + i % 10;
				Message input = type switch
				{
					MessageTypes.Execution => new ExecutionMessage
					{
						SecurityId = id, LocalTime = time, ServerTime = time, DataTypeEx = DataType.Ticks,
						TradePrice = price, TradeVolume = 10, TradeId = i + 1,
					},
					MessageTypes.QuoteChange => new QuoteChangeMessage
					{
						SecurityId = id, LocalTime = time, ServerTime = time,
						Bids = [new(price - 1, 10)], Asks = [new(price + 1, 10)],
					},
					_ => Bar(id, i),
				};
				await emulator.SendInMessageAsync(input, CancellationToken);
			}

			if (dataType.IsCandles)
			{
				var end = _start.AddMinutes(count + 1);
				await emulator.SendInMessageAsync(new TimeMessage { LocalTime = end, ServerTime = end }, CancellationToken);
			}

			AreEqual(count, received);
		});
	}

	private static TimeFrameCandleMessage Bar(SecurityId id, int index)
	{
		var time = _start.AddMinutes(index);
		var price = 100m + Math.Abs(index % 40 - 20);
		return new()
		{
			SecurityId = id, TypedArg = _frame, LocalTime = time, OpenTime = time, CloseTime = time + _frame - TimeSpan.FromTicks(1),
			OpenPrice = price, LowPrice = price - 1, HighPrice = price + 1, ClosePrice = price + 0.1m,
			TotalVolume = 1000, State = CandleStates.Finished,
		};
	}

	[TestMethod, Timeout(180_000, CooperativeCancellation = true)]
	public async Task TradeWithProtection()
	{
		var count = _full ? 10_000 : 300;
		var security = Helper.CreateSecurity(100);
		var id = security.ToSecurityId();
		var storage = Helper.MemorySystem.GetStorage(Helper.MemorySystem.GetSubTemp());
		await storage.GetTimeFrameCandleMessageStorage(id, _frame)
			.SaveAsync(Enumerable.Range(0, count).Select(i => Bar(id, i)), CancellationToken);

		await MeasureAsync("ProtectedSMA", count, 96 * 1024, async () =>
		{
			var portfolio = Portfolio.CreateSimulator();
			await using var connector = BacktestingTests.CreateDeterministicConnector(
				new CollectionSecurityProvider([security]), new CollectionPortfolioProvider([portfolio]),
				storage, _start, _start.AddMinutes(count + 1));
			using var strategy = CreateStrategy(security, portfolio, 3, 12);
			strategy.Connector = connector;
			var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			connector.StateChanged2 += state =>
			{
				if (state == ChannelStates.Stopped)
					stopped.TrySetResult();
			};
			connector.Error += error => stopped.TrySetException(error);
			strategy.Error += (_, error) => stopped.TrySetException(error);
			var bars = 0;
			strategy.CandleReceived += (_, bar) =>
			{
				if (bar.State == CandleStates.Finished)
					bars++;
			};

			strategy.Reset();
			await strategy.StartAsync(CancellationToken);
			connector.Connect();
			await connector.StartAsync(CancellationToken);
			await stopped.Task.WaitAsync(CancellationToken);
			AreEqual(count, bars);
			IsTrue(strategy.MyTrades.Count() >= count / 20);
		});
	}

	private static SmaStrategy CreateStrategy(Security security, Portfolio portfolio, int fast, int slow)
		=> new()
		{
			Security = security, Portfolio = portfolio, Short = fast, Long = slow, Volume = 1,
			CandleType = _frame.TimeFrame(), StopValue = new(2, UnitTypes.Absolute),
			TakeValue = new(3, UnitTypes.Absolute), RandomProvider = new SeededRandomProvider(42),
		};

	[TestMethod, Timeout(120_000, CooperativeCancellation = true)]
	public async Task RelativeVigor()
	{
		var count = _full ? 100_000 : 1_000;
		var id = Helper.CreateSecurityId();
		await MeasureAsync("RVI44x9", count, 4 * 1024, () =>
		{
			var rvi = new RelativeVigorIndex();
			rvi.Average.Length = 44;
			rvi.Signal.Length = 9;
			for (var i = 0; i < count; i++)
			{
				var bar = Bar(id, i);
				bar.ClosePrice = bar.OpenPrice + (i % 7 - 3) * 0.1m;
				rvi.Process(bar);
			}

			IsTrue(rvi.IsFormed);
			return Task.CompletedTask;
		});
	}

	[TestMethod, Timeout(240_000, CooperativeCancellation = true)]
	[CLSCompliant(false)]
	[DataRow(false, 1)]
	[DataRow(false, 4)]
	[DataRow(true, 1)]
	[DataRow(true, 4)]
	public async Task Optimize(bool genetic, int batch)
	{
		var iterations = _full ? 16 : 4;
		var bars = _full ? 1_200 : 180;
		var security = Helper.CreateSecurity(100);
		var id = security.ToSecurityId();
		var storage = Helper.MemorySystem.GetStorage(Helper.MemorySystem.GetSubTemp());
		await storage.GetTimeFrameCandleMessageStorage(id, _frame)
			.SaveAsync(Enumerable.Range(0, bars).Select(i => Bar(id, i)), CancellationToken);
		var end = _start.AddMinutes(bars + 1);

		await MeasureAsync((genetic ? "Genetic" : "Grid") + batch, iterations, bars * 64 * 1024, async () =>
		{
			var portfolio = Portfolio.CreateSimulator();
			var securities = new CollectionSecurityProvider([security]);
			var portfolios = new CollectionPortfolioProvider([portfolio]);
			using BaseOptimizer optimizer = genetic
				? new GeneticOptimizer(securities, portfolios, storage, Paths.FileSystem)
				: new BruteForceOptimizer(securities, portfolios, storage);
			optimizer.EmulationSettings.BatchSize = batch;
			optimizer.EmulationSettings.MaxIterations = iterations;

			IEnumerable<(Strategy, IStrategyParam[])> Grid()
			{
				for (var i = 0; i < iterations; i++)
				{
					var s = CreateStrategy(security, portfolio, 3 + i % 4, 12 + i / 4);
					yield return (s, [s.Parameters[nameof(s.Short)], s.Parameters[nameof(s.Long)]]);
				}
			}

			var results = 0;
			var trades = 0;
			var started = 0;
			optimizer.StrategyInitialized += (s, _) =>
			{
				Interlocked.Increment(ref started);
				s.OwnTradeReceived += (_, _) => Interlocked.Increment(ref trades);
			};
			if (optimizer is GeneticOptimizer ga)
			{
				using var strategy = CreateStrategy(security, portfolio, 3, 12);
				ga.Settings.PopulationMax = ga.Settings.Population = iterations * 2;
				ga.Settings.GenerationsMax = 2;
				(IStrategyParam, object, object, object, IEnumerable)[] parameters =
				[
					(strategy.Parameters[nameof(strategy.Short)], 2, 10, 1, null),
					(strategy.Parameters[nameof(strategy.Long)], 11, 35, 1, null),
				];
				await foreach (var _ in ga.RunAsync(_start, end, strategy, parameters, s => s.PnL, cancellationToken: CancellationToken))
					results++;
			}
			else
			{
				await foreach (var _ in ((BruteForceOptimizer)optimizer).RunAsync(_start, end, Grid(), CancellationToken))
					results++;
			}

			AreEqual(iterations, started, $"Started {started}, produced {results} results and {trades} trades.");
			AreEqual(iterations, results);
			IsTrue(trades >= iterations, $"Expected executions during optimization, got {trades}.");
		});
	}
}
