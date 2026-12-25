namespace StockSharp.Tests;

using StockSharp.Algo.Candles.Compression;

/// <summary>
/// Unit tests for individual CandleBuilder classes.
/// Tests the core candle building logic directly.
/// </summary>
[TestClass]
public class CandleBuilderTests : BaseTestClass
{
	#region Mock Infrastructure

	private class MockExchangeInfoProvider : IExchangeInfoProvider
	{
		IEnumerable<ExchangeBoard> IExchangeInfoProvider.Boards => [ExchangeBoard.Associated];
		IEnumerable<Exchange> IExchangeInfoProvider.Exchanges => [Exchange.Test];

		event Action<ExchangeBoard> IExchangeInfoProvider.BoardAdded { add { } remove { } }
		event Action<Exchange> IExchangeInfoProvider.ExchangeAdded { add { } remove { } }
		event Action<ExchangeBoard> IExchangeInfoProvider.BoardRemoved { add { } remove { } }
		event Action<Exchange> IExchangeInfoProvider.ExchangeRemoved { add { } remove { } }

		ValueTask IExchangeInfoProvider.InitAsync(CancellationToken cancellationToken) => default;
		ExchangeBoard IExchangeInfoProvider.TryGetExchangeBoard(string code) => ExchangeBoard.Associated;
		Exchange IExchangeInfoProvider.TryGetExchange(string code) => Exchange.Test;
		void IExchangeInfoProvider.Save(ExchangeBoard board) { }
		void IExchangeInfoProvider.Save(Exchange exchange) { }
		void IExchangeInfoProvider.Delete(ExchangeBoard board) { }
		void IExchangeInfoProvider.Delete(Exchange exchange) { }
		IEnumerable<BoardMessage> IBoardMessageProvider.Lookup(BoardLookupMessage criteria) => [];
	}

	private class MockCandleBuilderSubscription : ICandleBuilderSubscription
	{
		public MarketDataMessage Message { get; set; }
		public CandleMessage CurrentCandle { get; set; }
		public VolumeProfileBuilder VolumeProfile { get; set; }
	}

	private class MockTransform : ICandleBuilderValueTransform
	{
		public DataType BuildFrom { get; set; } = DataType.Ticks;
		public decimal Price { get; set; }
		public decimal? Volume { get; set; }
		public Sides? Side { get; set; }
		public DateTime Time { get; set; }
		public decimal? OpenInterest { get; set; }
		public IEnumerable<CandlePriceLevel> PriceLevels { get; set; }

		public bool Process(Message message) => true;
	}

	private static SecurityId CreateSecurityId() => Helper.CreateSecurityId("TEST", "BOARD");

	#endregion

	#region TickCandleBuilder Tests

	/// <summary>
	/// TickCandleBuilder: creates new candle after specified tick count.
	/// </summary>
	[TestMethod]
	public void TickCandleBuilder_CreatesNewCandleAfterTickCount()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new TickCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<TickCandleMessage>(3), // 3 ticks per candle
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();
		var candles = new List<CandleMessage>();

		// Process 7 ticks with prices: 100, 101, 102, 103, 104, 105, 106
		// First candle (3 ticks): O=100, H=102, L=100, C=102, V=30
		// Second candle (3 ticks): O=103, H=105, L=103, C=105, V=30
		// Third candle (1 tick): O=106, H=106, L=106, C=106, V=10
		for (int i = 0; i < 7; i++)
		{
			var transform = new MockTransform
			{
				Price = 100 + i,
				Volume = 10,
				Time = baseTime.AddSeconds(i),
				Side = Sides.Buy
			};

			foreach (var candle in builder.Process(subscription, transform))
			{
				candles.Add(candle);
			}
		}

		// Should have multiple candles with state changes
		var finishedCandles = candles.Where(c => c.State == CandleStates.Finished).ToList();
		(finishedCandles.Count >= 2).AssertTrue("Should have at least 2 finished candles");

		// Get unique finished candles by OpenTime
		var uniqueFinished = finishedCandles
			.GroupBy(c => c.OpenTime)
			.Select(g => g.Last())
			.OrderBy(c => c.OpenTime)
			.ToList();

		// First finished candle: prices 100, 101, 102
		var firstFinished = uniqueFinished.First();
		AreEqual(3, firstFinished.TotalTicks, "First candle should have 3 ticks");
		AreEqual(100m, firstFinished.OpenPrice, "First candle Open should be 100");
		AreEqual(102m, firstFinished.HighPrice, "First candle High should be 102");
		AreEqual(100m, firstFinished.LowPrice, "First candle Low should be 100");
		AreEqual(102m, firstFinished.ClosePrice, "First candle Close should be 102");
		AreEqual(30m, firstFinished.TotalVolume, "First candle Volume should be 30");

		// Second finished candle: prices 103, 104, 105
		var secondFinished = uniqueFinished.Skip(1).First();
		AreEqual(3, secondFinished.TotalTicks, "Second candle should have 3 ticks");
		AreEqual(103m, secondFinished.OpenPrice, "Second candle Open should be 103");
		AreEqual(105m, secondFinished.HighPrice, "Second candle High should be 105");
		AreEqual(103m, secondFinished.LowPrice, "Second candle Low should be 103");
		AreEqual(105m, secondFinished.ClosePrice, "Second candle Close should be 105");
		AreEqual(30m, secondFinished.TotalVolume, "Second candle Volume should be 30");
	}

	/// <summary>
	/// TickCandleBuilder: single tick creates active candle.
	/// </summary>
	[TestMethod]
	public void TickCandleBuilder_SingleTick_CreatesActiveCandle()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new TickCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<TickCandleMessage>(10),
			}
		};

		var transform = new MockTransform
		{
			Price = 100,
			Volume = 50,
			Time = DateTime.UtcNow,
			Side = Sides.Buy
		};

		var result = builder.Process(subscription, transform).ToList();

		AreEqual(1, result.Count);
		var candle = result[0] as TickCandleMessage;
		IsNotNull(candle);
		AreEqual(CandleStates.Active, candle.State);
		AreEqual(1, candle.TotalTicks);

		// Verify OHLCV - single tick means O=H=L=C
		AreEqual(100m, candle.OpenPrice, "Open should be 100");
		AreEqual(100m, candle.HighPrice, "High should be 100");
		AreEqual(100m, candle.LowPrice, "Low should be 100");
		AreEqual(100m, candle.ClosePrice, "Close should be 100");
		AreEqual(50m, candle.TotalVolume, "Volume should be 50");
		AreEqual(50m, candle.BuyVolume, "BuyVolume should be 50");
	}

	#endregion

	#region VolumeCandleBuilder Tests

	/// <summary>
	/// VolumeCandleBuilder: creates new candle when volume threshold reached.
	/// </summary>
	[TestMethod]
	public void VolumeCandleBuilder_CreatesNewCandleOnVolumeThreshold()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new VolumeCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<VolumeCandleMessage>(100m), // 100 volume per candle
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();
		var candles = new List<CandleMessage>();

		// Send trades: prices 100, 101, 102, 103, 104; volumes 30, 40, 30, 50, 60
		// First candle finishes at tick 3 (vol=100): O=100, H=102, L=100, C=102, V=100
		// Second candle continues...
		var prices = new[] { 100m, 101m, 102m, 103m, 104m };
		var volumes = new[] { 30m, 40m, 30m, 50m, 60m };
		for (int i = 0; i < volumes.Length; i++)
		{
			var transform = new MockTransform
			{
				Price = prices[i],
				Volume = volumes[i],
				Time = baseTime.AddSeconds(i),
				Side = Sides.Buy
			};

			foreach (var candle in builder.Process(subscription, transform))
			{
				candles.Add(candle);
			}
		}

		var finishedCandles = candles.Where(c => c.State == CandleStates.Finished).ToList();

		// Get unique finished candles
		var uniqueFinished = finishedCandles
			.GroupBy(c => c.OpenTime)
			.Select(g => g.Last())
			.OrderBy(c => c.OpenTime)
			.ToList();

		// Only 1 finished candle - second candle needs another tick to trigger finish check
		AreEqual(1, uniqueFinished.Count, "Should have exactly 1 finished candle");

		// First finished candle: prices 100, 101, 102 (vol 30+40+30=100)
		var firstFinished = uniqueFinished[0];
		AreEqual(100m, firstFinished.TotalVolume, "First candle volume should be 100");
		AreEqual(100m, firstFinished.OpenPrice, "First candle Open should be 100");
		AreEqual(102m, firstFinished.HighPrice, "First candle High should be 102");
		AreEqual(100m, firstFinished.LowPrice, "First candle Low should be 100");
		AreEqual(102m, firstFinished.ClosePrice, "First candle Close should be 102");
		AreEqual(3, firstFinished.TotalTicks, "First candle should have 3 ticks");

		// Second candle is still active: prices 103, 104 (vol 50+60=110)
		var currentCandle = subscription.CurrentCandle as VolumeCandleMessage;
		IsNotNull(currentCandle);
		AreEqual(CandleStates.Active, currentCandle.State, "Current candle should be Active");
		AreEqual(110m, currentCandle.TotalVolume, "Current candle volume should be 110");
		AreEqual(103m, currentCandle.OpenPrice, "Current candle Open should be 103");
		AreEqual(104m, currentCandle.HighPrice, "Current candle High should be 104");
		AreEqual(103m, currentCandle.LowPrice, "Current candle Low should be 103");
		AreEqual(104m, currentCandle.ClosePrice, "Current candle Close should be 104");
		AreEqual(2, currentCandle.TotalTicks, "Current candle should have 2 ticks");
	}

	/// <summary>
	/// VolumeCandleBuilder: accumulates volume correctly.
	/// </summary>
	[TestMethod]
	public void VolumeCandleBuilder_AccumulatesVolume()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new VolumeCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<VolumeCandleMessage>(1000m), // Large threshold so we stay in one candle
			}
		};

		var baseTime = DateTime.UtcNow;

		// Send 5 trades with varying prices: 100, 105, 95, 102, 98
		// Expected: O=100, H=105, L=95, C=98, V=50
		var prices = new[] { 100m, 105m, 95m, 102m, 98m };
		for (int i = 0; i < 5; i++)
		{
			var transform = new MockTransform
			{
				Price = prices[i],
				Volume = 10m,
				Time = baseTime.AddSeconds(i)
			};

			foreach (var _ in builder.Process(subscription, transform)) { }
		}

		var currentCandle = subscription.CurrentCandle as VolumeCandleMessage;
		IsNotNull(currentCandle);
		AreEqual(50m, currentCandle.TotalVolume, "Should accumulate 5 * 10 = 50 volume");
		AreEqual(100m, currentCandle.OpenPrice, "Open should be 100");
		AreEqual(105m, currentCandle.HighPrice, "High should be 105");
		AreEqual(95m, currentCandle.LowPrice, "Low should be 95");
		AreEqual(98m, currentCandle.ClosePrice, "Close should be 98");
		AreEqual(5, currentCandle.TotalTicks, "TotalTicks should be 5");
	}

	#endregion

	#region RangeCandleBuilder Tests

	/// <summary>
	/// RangeCandleBuilder: creates new candle when price range exceeded.
	/// </summary>
	[TestMethod]
	public void RangeCandleBuilder_CreatesNewCandleOnRangeExceeded()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new RangeCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RangeCandleMessage>(new Unit(5m)), // 5 point range
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();
		var candles = new List<CandleMessage>();

		// Prices: 100, 102, 104, 106, 107 - range becomes 6 at 106, then 7th tick triggers finish check
		// IsCandleFinishedBeforeChange checks BEFORE the new tick is processed, so we need
		// a tick after range is exceeded to trigger the new candle creation
		// First candle: O=100, H=106, L=100, C=106, V=40 (4 ticks before range exceeded)
		var prices = new[] { 100m, 102m, 104m, 106m, 107m };
		var volumes = new[] { 10m, 10m, 10m, 10m, 15m };
		for (int i = 0; i < prices.Length; i++)
		{
			var transform = new MockTransform
			{
				Price = prices[i],
				Volume = volumes[i],
				Time = baseTime.AddSeconds(i)
			};

			foreach (var candle in builder.Process(subscription, transform))
			{
				candles.Add(candle);
			}
		}

		// Should have created new candle when range exceeded 5 (on the 5th tick when check sees range=6)
		var finishedCandles = candles.Where(c => c.State == CandleStates.Finished).ToList();

		// Get unique finished candles
		var uniqueFinished = finishedCandles
			.GroupBy(c => c.OpenTime)
			.Select(g => g.Last())
			.ToList();

		AreEqual(1, uniqueFinished.Count, "Should have exactly 1 finished candle");

		// First finished candle: prices 100, 102, 104, 106 (range=6 exceeded threshold=5)
		var firstFinished = uniqueFinished[0];
		AreEqual(100m, firstFinished.OpenPrice, "Finished candle Open should be 100");
		AreEqual(106m, firstFinished.HighPrice, "Finished candle High should be 106");
		AreEqual(100m, firstFinished.LowPrice, "Finished candle Low should be 100");
		AreEqual(106m, firstFinished.ClosePrice, "Finished candle Close should be 106");
		AreEqual(40m, firstFinished.TotalVolume, "Finished candle Volume should be 40");
		AreEqual(4, firstFinished.TotalTicks, "Finished candle should have 4 ticks");

		// Verify current (active) candle started with tick 107
		var currentCandle = subscription.CurrentCandle as RangeCandleMessage;
		IsNotNull(currentCandle);
		AreEqual(CandleStates.Active, currentCandle.State, "Current candle should be Active");
		AreEqual(107m, currentCandle.OpenPrice, "Current candle Open should be 107");
		AreEqual(15m, currentCandle.TotalVolume, "Current candle Volume should be 15");
		AreEqual(1, currentCandle.TotalTicks, "Current candle should have 1 tick");
	}

	/// <summary>
	/// RangeCandleBuilder: tracks high and low correctly.
	/// </summary>
	[TestMethod]
	public void RangeCandleBuilder_TracksHighLowCorrectly()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new RangeCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RangeCandleMessage>(new Unit(100m)), // Large range so we stay in one candle
			}
		};

		var baseTime = DateTime.UtcNow;
		var prices = new[] { 100m, 105m, 95m, 102m }; // O=100, H=105, L=95, C=102
		var volumes = new[] { 20m, 30m, 25m, 15m }; // Total = 90

		for (int i = 0; i < prices.Length; i++)
		{
			var transform = new MockTransform
			{
				Price = prices[i],
				Volume = volumes[i],
				Time = baseTime
			};

			foreach (var _ in builder.Process(subscription, transform)) { }
			baseTime = baseTime.AddSeconds(1);
		}

		var currentCandle = subscription.CurrentCandle as RangeCandleMessage;
		IsNotNull(currentCandle);
		AreEqual(100m, currentCandle.OpenPrice, "Open should be first price 100");
		AreEqual(105m, currentCandle.HighPrice, "High should be 105");
		AreEqual(95m, currentCandle.LowPrice, "Low should be 95");
		AreEqual(102m, currentCandle.ClosePrice, "Close should be last price 102");
		AreEqual(90m, currentCandle.TotalVolume, "TotalVolume should be 90");
		AreEqual(4, currentCandle.TotalTicks, "TotalTicks should be 4");
	}

	#endregion

	#region RenkoCandleBuilder Tests

	[TestMethod]
	[DataRow(0)]
	[DataRow(-1)]
	public void RenkoCandleBuilder_NonPositiveBoxSize_IsRejected(int boxSize)
	{
		var builder = new RenkoCandleBuilder(new MockExchangeInfoProvider());
		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RenkoCandleMessage>(new Unit(boxSize)),
			}
		};

		ThrowsExactly<ArgumentOutOfRangeException>(() => builder.Process(subscription, new MockTransform
		{
			Price = 100m,
			Volume = 1m,
			Time = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind(),
		}).ToArray());
	}

	[TestMethod]
	public void RenkoCandleBuilder_BoxTooLargeForThePerValueLimit_IsHandled()
	{
		var builder = new RenkoCandleBuilder(new MockExchangeInfoProvider());
		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RenkoCandleMessage>(new Unit(decimal.MaxValue / 2m)),
			}
		};

		var time = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		builder.Process(subscription, new MockTransform { Price = 0m, Volume = 1m, Time = time }).ToArray();
		var result = builder.Process(subscription, new MockTransform { Price = 1m, Volume = 2m, Time = time.AddSeconds(1) }).ToArray();

		result.Length.AssertEqual(1);
		var current = (RenkoCandleMessage)subscription.CurrentCandle;
		current.State.AssertEqual(CandleStates.Active);
		current.ClosePrice.AssertEqual(1m);
		current.TotalVolume.AssertEqual(3m);
	}

	/// <summary>
	/// RenkoCandleBuilder: generates multiple bricks on large price movement.
	/// </summary>
	[TestMethod]
	public void RenkoCandleBuilder_GeneratesMultipleBricksOnLargePriceMove()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new RenkoCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RenkoCandleMessage>(new Unit(10m)), // 10 point brick size
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();
		var candles = new List<CandleMessage>();

		// First price establishes baseline
		var transform1 = new MockTransform { Price = 100m, Volume = 10, Time = baseTime };
		foreach (var c in builder.Process(subscription, transform1))
			candles.Add(c);

		// Large move: 100 -> 145 = 4.5 boxes = 4 finished bricks
		var transform2 = new MockTransform { Price = 145m, Volume = 20, Time = baseTime.AddSeconds(1) };
		foreach (var c in builder.Process(subscription, transform2))
			candles.Add(c);

		// Deduplicate by reference identity: the first brick is yielded as Active then mutated to
		// Finished, so it appears twice. Large move 100 -> 145 = floor(45/10) = 4 finished bricks
		// (100->110, 110->120, 120->130, 130->140) plus the still-active partial 140->145.
		var finishedCandles = candles
			.Where(c => c.State == CandleStates.Finished)
			.Distinct()
			.Cast<RenkoCandleMessage>()
			.OrderBy(c => c.OpenPrice)
			.ToList();

		finishedCandles.Count.AssertEqual(4, "Should generate exactly 4 finished bricks from 100->145 with box size 10");

		// Each finished brick spans exactly one box with exact, contiguous prices.
		var expectedOpens = new[] { 100m, 110m, 120m, 130m };
		for (var i = 0; i < finishedCandles.Count; i++)
		{
			var brick = finishedCandles[i];

			// Renko: High >= max(Open, Close), Low <= min(Open, Close)
			(brick.HighPrice >= brick.OpenPrice).AssertTrue("High should be >= Open");
			(brick.HighPrice >= brick.ClosePrice).AssertTrue("High should be >= Close");
			(brick.LowPrice <= brick.OpenPrice).AssertTrue("Low should be <= Open");
			(brick.LowPrice <= brick.ClosePrice).AssertTrue("Low should be <= Close");

			// Exact brick prices: Open at the box boundary, Close one box higher.
			brick.OpenPrice.AssertEqual(expectedOpens[i], "Brick Open should be at the box boundary");
			brick.ClosePrice.AssertEqual(expectedOpens[i] + 10m, "Upward brick Close should be one box above Open");
		}
	}

	/// <summary>
	/// RenkoCandleBuilder: every brick of a large move reaches the connector subscription, although all bricks after
	/// the first open at the same instant.
	/// </summary>
	[TestMethod]
	public void RenkoCandleBuilder_BricksOfOneLargeMove_AllReachTheSubscription()
	{
		var securityId = CreateSecurityId();
		var dataType = DataType.Create<RenkoCandleMessage>(new Unit(10m));

		var builder = new RenkoCandleBuilder(new MockExchangeInfoProvider());
		var builderSubscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage { SecurityId = securityId, DataType2 = dataType }
		};

		var manager = new ConnectorSubscriptionManager(new TestReceiver(), new IncrementalIdGenerator(), true);
		var subscription = new Subscription(new MarketDataMessage { IsSubscribe = true, SecurityId = securityId, DataType2 = dataType });
		manager.Subscribe(subscription);
		manager.ProcessResponse(new SubscriptionResponseMessage { OriginalTransactionId = subscription.TransactionId }, out _, out _, out _);

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();
		var built = new List<decimal>();
		var delivered = new List<decimal>();

		// 100 -> 145 with a 10 point box finishes four bricks in one update.
		foreach (var (price, time) in new[] { (100m, baseTime), (145m, baseTime.AddSeconds(1)) })
		{
			foreach (var candle in builder.Process(builderSubscription, new MockTransform { Price = price, Volume = 1, Time = time }))
			{
				// The builder adapter forwards a copy of every candle the builder yields.
				var copy = candle.TypedClone();
				copy.SetSubscriptionIds([subscription.TransactionId]);

				if (copy.State == CandleStates.Finished)
					built.Add(copy.OpenPrice);

				delivered.AddRange(manager.UpdateCandles(copy).Where(r => r.candle.State == CandleStates.Finished).Select(r => r.candle.OpenPrice));
			}
		}

		built.SequenceEqual([100m, 110m, 120m, 130m]).AssertTrue($"The builder finishes four bricks, got {string.Join(", ", built)}.");
		delivered.SequenceEqual(built).AssertTrue($"Every finished brick must reach the subscription, got the ones opening at {string.Join(", ", delivered)}.");
	}

	/// <summary>
	/// RenkoCandleBuilder: a box finer than the price grid still advances the brick series.
	/// </summary>
	[TestMethod]
	public void RenkoCandleBuilder_BoxFinerThanPriceStep_StaysBounded()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new RenkoCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				PriceStep = 0.1m,
				// Below PriceStep / 2, so every brick price rounds back onto its own open.
				DataType2 = DataType.Create<RenkoCandleMessage>(new Unit(0.02m)),
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();
		var candles = new List<CandleMessage>();

		const int tickCount = 100;
		var price = 100m;

		// A monotone walk of one price step per tick.
		for (var i = 0; i <= tickCount; i++)
		{
			var transform = new MockTransform { Price = price, Volume = 1m, Time = baseTime.AddSeconds(i) };

			foreach (var c in builder.Process(subscription, transform))
				candles.Add(c);

			price += 0.1m;
		}

		var finishedCandles = candles
			.Where(c => c.State == CandleStates.Finished)
			.Distinct()
			.ToList();

		// Brick prices are snapped onto the security price grid, so one brick per price step is the
		// most the walk can produce. If a brick cannot advance its own open, every following tick
		// re-derives the box count from the same stale open and production becomes quadratic.
		finishedCandles.Count.AssertEqual(tickCount, "Brick count must stay linear in the price path");

		((RenkoCandleMessage)subscription.CurrentCandle).OpenPrice.AssertEqual(110m, "The brick series must advance with the price");
	}

	/// <summary>
	/// A gap is ordinary market data: a halt that reopens far away, a fat-fingered print, a feed
	/// that momentarily quotes another instrument. Whatever the number is, it is one tick, and the
	/// builder has to keep serving the subscription after it. An exception thrown out of the
	/// builder takes down the whole candle stream - every chart and every strategy fed by it -
	/// and names none of the prices that caused it.
	/// </summary>
	[TestMethod]
	public void RenkoCandleBuilder_APriceGapTooWideToCountInBoxesLeavesTheStreamRunning()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new RenkoCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RenkoCandleMessage>(new Unit(0.01m)),
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		foreach (var _ in builder.Process(subscription, new MockTransform { Price = 100m, Volume = 1m, Time = baseTime }))
		{
		}

		// 30 000 000 sits 2 999 990 000 boxes of 0.01 above 100 - more boxes than an int can count.
		var gap = new MockTransform { Price = 30_000_000m, Volume = 1m, Time = baseTime.AddSeconds(1) };

		const int brickLimit = 10_000;

		var produced = 0;
		Exception error = null;

		try
		{
			// Enumerated lazily and cut short, so a builder that means to draw billions of bricks
			// is reported as unbounded instead of hanging the run.
			foreach (var _ in builder.Process(subscription, gap))
			{
				if (++produced > brickLimit)
					break;
			}
		}
		catch (Exception ex)
		{
			error = ex;
		}

		error.AssertNull();

		IsLessOrEqual(produced, brickLimit, "one gapped tick must not be answered with an unbounded run of bricks");
	}

	/// <summary>
	/// One tick is one number, and the subscriber is holding every candle it is handed. A move
	/// that is worth a hundred million boxes says the price is broken, not that the user wants a
	/// hundred million bricks drawn: that is minutes of one thread and gigabytes of messages for
	/// a chart nobody can read. The builder must bound what a single tick can cost.
	/// </summary>
	[TestMethod]
	public void RenkoCandleBuilder_OneTickNeverTurnsIntoAnUnboundedRunOfBricks()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new RenkoCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RenkoCandleMessage>(new Unit(0.01m)),
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		foreach (var _ in builder.Process(subscription, new MockTransform { Price = 100m, Volume = 1m, Time = baseTime }))
		{
		}

		// 1 000 100 is 100 000 000 boxes of 0.01 above 100: a count an int holds comfortably, so
		// nothing stops the builder from materializing a brick for every one of them.
		var gap = new MockTransform { Price = 1_000_100m, Volume = 1m, Time = baseTime.AddSeconds(1) };

		const int brickLimit = 100_000;

		var produced = 0;

		// Lazy enumeration cut short at the cap: what is measured is how many bricks the builder
		// is willing to hand over for a single tick, not how long it takes to hand them over.
		foreach (var _ in builder.Process(subscription, gap))
		{
			if (++produced > brickLimit)
				break;
		}

		IsLessOrEqual(produced, brickLimit, "the bricks one tick may produce must be capped");
	}

	[TestMethod]
	public void RenkoCandleBuilder_CappedGapPreservesVolumeAndContinuesAtTheObservedPrice()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new RenkoCandleBuilder(provider);
		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RenkoCandleMessage>(new Unit(1m)),
			}
		};

		var time = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();
		builder.Process(subscription, new MockTransform { Price = 100m, Volume = 2m, Time = time }).ToArray();

		var gap = builder.Process(subscription, new MockTransform
		{
			Price = 20_100m,
			Volume = 3m,
			Time = time.AddSeconds(1),
		}).Select(c => c.TypedClone()).ToArray();

		IsLessOrEqual(gap.Length, 10_000, "one source value has a bounded output cost");
		gap.Sum(c => c.TotalVolume).AssertEqual(5m, "the old brick and the gapped tick keep all their volume");

		var current = (RenkoCandleMessage)subscription.CurrentCandle;
		current.OpenPrice.AssertEqual(20_100m, "a truncated gap is acknowledged instead of being regenerated on every following tick");
		var carriedVolume = current.TotalVolume;

		var next = builder.Process(subscription, new MockTransform
		{
			Price = 20_100.5m,
			Volume = 1m,
			Time = time.AddSeconds(2),
		}).ToArray();

		next.Length.AssertEqual(1, "a sub-box move after the gap updates the current brick once");
		((RenkoCandleMessage)subscription.CurrentCandle).TotalVolume.AssertEqual(carriedVolume + 1m);
	}

	/// <summary>
	/// RenkoCandleBuilder: small price movements don't create new bricks.
	/// </summary>
	[TestMethod]
	public void RenkoCandleBuilder_SmallMovements_NoNewBricks()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new RenkoCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RenkoCandleMessage>(new Unit(10m)),
			}
		};

		var baseTime = DateTime.UtcNow;
		var candles = new List<CandleMessage>();

		// Small movements within one brick: O=100, H=104, L=98, C=99
		var prices = new[] { 100m, 102m, 98m, 104m, 99m };
		var volumes = new[] { 10m, 20m, 15m, 25m, 30m }; // Total = 100

		for (int i = 0; i < prices.Length; i++)
		{
			var transform = new MockTransform { Price = prices[i], Volume = volumes[i], Time = baseTime };
			foreach (var c in builder.Process(subscription, transform))
				candles.Add(c);
			baseTime = baseTime.AddSeconds(1);
		}

		var finishedCandles = candles.Where(c => c.State == CandleStates.Finished).ToList();
		AreEqual(0, finishedCandles.Count, "Small movements should not create finished bricks");

		// Verify active candle OHLCV
		var currentCandle = subscription.CurrentCandle as RenkoCandleMessage;
		IsNotNull(currentCandle);
		AreEqual(100m, currentCandle.TotalVolume, "TotalVolume should be 100");
		AreEqual(5, currentCandle.TotalTicks, "TotalTicks should be 5");
	}

	/// <summary>
	/// RenkoCandleBuilder: downward movement creates bricks.
	/// </summary>
	[TestMethod]
	public void RenkoCandleBuilder_DownwardMovement_CreatesBricks()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new RenkoCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RenkoCandleMessage>(new Unit(10m)),
			}
		};

		var baseTime = DateTime.UtcNow;
		var candles = new List<CandleMessage>();

		// Establish baseline
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 100m, Volume = 10, Time = baseTime }))
			candles.Add(c);

		// Large downward move: 100 -> 55 = 4.5 boxes down
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 55m, Volume = 20, Time = baseTime.AddSeconds(1) }))
			candles.Add(c);

		// Deduplicate by reference identity (first brick is yielded as Active then mutated to
		// Finished). Large downward move 100 -> 55 = floor(45/10) = 4 finished bricks
		// (100->90, 90->80, 80->70, 70->60) plus the still-active partial 60->55.
		var finishedCandles = candles
			.Where(c => c.State == CandleStates.Finished)
			.Distinct()
			.Cast<RenkoCandleMessage>()
			.OrderByDescending(c => c.OpenPrice)
			.ToList();

		finishedCandles.Count.AssertEqual(4, "Downward movement 100->55 should create exactly 4 bricks");

		// Each downward brick must span exactly one box down: Open - Close == box size.
		var expectedOpens = new[] { 100m, 90m, 80m, 70m };
		for (var i = 0; i < finishedCandles.Count; i++)
		{
			var brick = finishedCandles[i];

			(brick.OpenPrice - brick.ClosePrice).AssertEqual(10m, "Downward brick: Open - Close should equal box size");
			(brick.HighPrice >= brick.OpenPrice).AssertTrue("High should be >= Open");
			(brick.LowPrice <= brick.ClosePrice).AssertTrue("Low should be <= Close");

			// Exact contiguous brick prices.
			brick.OpenPrice.AssertEqual(expectedOpens[i], "Brick Open should be at the box boundary");
			brick.ClosePrice.AssertEqual(expectedOpens[i] - 10m, "Downward brick Close should be one box below Open");
		}
	}

	#endregion

	#region PnFCandleBuilder Tests

	/// <summary>
	/// PnFCandleBuilder: upward column (X) formation.
	/// </summary>
	[TestMethod]
	public void PnFCandleBuilder_UpwardColumn_Formation()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new PnFCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<PnFCandleMessage>(new PnFArg { BoxSize = new Unit(1m), ReversalAmount = 3 }),
			}
		};

		var baseTime = DateTime.UtcNow;
		var candles = new List<CandleMessage>();

		// Rising prices - should form X column
		var prices = new[] { 100m, 101m, 102m, 103m, 104m };
		var volumes = new[] { 10m, 20m, 15m, 25m, 30m }; // Total = 100
		for (int i = 0; i < prices.Length; i++)
		{
			foreach (var c in builder.Process(subscription, new MockTransform { Price = prices[i], Volume = volumes[i], Time = baseTime }))
				candles.Add(c);
			baseTime = baseTime.AddSeconds(1);
		}

		var currentCandle = subscription.CurrentCandle as PnFCandleMessage;
		IsNotNull(currentCandle);
		// In X column: Open <= Close (bullish)
		(currentCandle.OpenPrice <= currentCandle.ClosePrice).AssertTrue("X column should have Open <= Close");
		// Verify OHLCV
		(currentCandle.HighPrice >= currentCandle.ClosePrice).AssertTrue("High should be >= Close");
		(currentCandle.LowPrice <= currentCandle.OpenPrice).AssertTrue("Low should be <= Open");
		AreEqual(100m, currentCandle.TotalVolume, "TotalVolume should be 100");
		AreEqual(5, currentCandle.TotalTicks, "TotalTicks should be 5");
	}

	/// <summary>
	/// PnFCandleBuilder: column reversal on sufficient price change.
	/// </summary>
	[TestMethod]
	public void PnFCandleBuilder_Reversal_OnSufficientPriceChange()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new PnFCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<PnFCandleMessage>(new PnFArg { BoxSize = new Unit(1m), ReversalAmount = 3 }),
			}
		};

		var baseTime = DateTime.UtcNow;
		var candles = new List<CandleMessage>();

		// Build X column
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 100m, Volume = 10, Time = baseTime }))
			candles.Add(c);
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 105m, Volume = 20, Time = baseTime.AddSeconds(1) }))
			candles.Add(c);

		// Reversal: drop by more than 3 boxes from high
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 101m, Volume = 15, Time = baseTime.AddSeconds(2) }))
			candles.Add(c);

		var finishedCandles = candles.Where(c => c.State == CandleStates.Finished).ToList();

		// Get unique finished candles
		var uniqueFinished = finishedCandles
			.GroupBy(c => c.OpenTime)
			.Select(g => g.Last())
			.ToList();

		AreEqual(1, uniqueFinished.Count, "Should have exactly 1 finished column");

		// Verify finished column OHLCV - should be upward X column (prices 100->105)
		var finishedColumn = uniqueFinished[0] as PnFCandleMessage;
		IsNotNull(finishedColumn);
		(finishedColumn.OpenPrice <= finishedColumn.ClosePrice).AssertTrue("Finished X column: Open <= Close");
		(finishedColumn.HighPrice >= finishedColumn.ClosePrice).AssertTrue("High should be >= Close");
		(finishedColumn.LowPrice <= finishedColumn.OpenPrice).AssertTrue("Low should be <= Open");
		AreEqual(30m, finishedColumn.TotalVolume, "TotalVolume should be 30 (10+20)");
		AreEqual(2, finishedColumn.TotalTicks, "TotalTicks should be 2");

		// Verify current (active) candle is O column (downward)
		var currentCandle = subscription.CurrentCandle as PnFCandleMessage;
		IsNotNull(currentCandle);
		AreEqual(CandleStates.Active, currentCandle.State, "Current candle should be Active");
		(currentCandle.OpenPrice >= currentCandle.ClosePrice).AssertTrue("O column: Open >= Close");
		AreEqual(15m, currentCandle.TotalVolume, "Current candle TotalVolume should be 15");
		AreEqual(1, currentCandle.TotalTicks, "Current candle TotalTicks should be 1");
	}

	/// <summary>
	/// A P&amp;F box is timestamped like any other candle: a reader is entitled to take
	/// <see cref="CandleMessage.CloseTime"/> as the moment the box last moved, even on a box that has
	/// only just been opened. Without it a freshly created box would leave that time empty, and
	/// anything that orders, charts or stores candles by their close would put the newest box in 1
	/// January 0001.
	/// </summary>
	[TestMethod]
	public void PnFCandleBuilder_NewBox_CarriesACloseTime()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new PnFCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<PnFCandleMessage>(new PnFArg { BoxSize = new Unit(1m), ReversalAmount = 3 }),
			}
		};

		var baseTime = new DateTime(2025, 3, 4, 10, 0, 0, DateTimeKind.Utc);

		// The very first value opens the first box.
		builder.Process(subscription, new MockTransform { Price = 100m, Volume = 10, Time = baseTime }).ToArray();

		var firstBox = (PnFCandleMessage)subscription.CurrentCandle;
		IsNotNull(firstBox);
		AreEqual(baseTime, firstBox.OpenTime, "the box opens at the time of the value that created it");
		AreEqual(baseTime, firstBox.CloseTime, "a box that has only just been opened closes at that same time, not at an empty one");

		// The box goes on rising, so it keeps the time of the value that last moved it.
		builder.Process(subscription, new MockTransform { Price = 105m, Volume = 20, Time = baseTime.AddSeconds(1) }).ToArray();

		AreEqual(baseTime.AddSeconds(1), firstBox.CloseTime, "a box that moved again closes at the time of the value that moved it");

		// A drop of more than the reversal amount finishes that box and opens a new one in the
		// opposite direction - the case where the new box is created rather than updated.
		builder.Process(subscription, new MockTransform { Price = 101m, Volume = 15, Time = baseTime.AddSeconds(2) }).ToArray();

		var reversalBox = (PnFCandleMessage)subscription.CurrentCandle;
		AreNotSame(firstBox, reversalBox, "the reversal opens a new box rather than going on with the old one");
		AreEqual(CandleStates.Finished, firstBox.State, "the box the reversal left behind is finished");
		AreEqual(baseTime.AddSeconds(1), firstBox.CloseTime, "the finished box keeps the time it last moved, not the time of the reversal");

		AreEqual(baseTime.AddSeconds(2), reversalBox.OpenTime, "the new box opens at the time of the value that reversed the column");
		AreEqual(baseTime.AddSeconds(2), reversalBox.CloseTime, "and closes at that same time while it holds only that one value");
	}

	#endregion

	#region HeikinAshiCandleBuilder Tests

	/// <summary>
	/// HeikinAshiCandleBuilder: smoothed open price calculation.
	/// </summary>
	[TestMethod]
	public void HeikinAshiCandleBuilder_SmoothedOpenPrice()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new HeikinAshiCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<HeikinAshiCandleMessage>(TimeSpan.FromMinutes(1)),
			}
		};

		var candles = new List<CandleMessage>();

		// First candle at 10:00
		var time1 = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 100m, Volume = 10, Time = time1 }))
			candles.Add(c);
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 110m, Volume = 20, Time = time1.AddSeconds(30) }))
			candles.Add(c);

		var firstCandle = subscription.CurrentCandle as HeikinAshiCandleMessage;
		IsNotNull(firstCandle);
		var firstOpen = firstCandle.OpenPrice;
		var firstClose = firstCandle.ClosePrice;
		AreEqual(30m, firstCandle.TotalVolume, "First candle TotalVolume should be 30");
		AreEqual(2, firstCandle.TotalTicks, "First candle TotalTicks should be 2");

		// Second candle at 10:01 - open should be smoothed
		var time2 = new DateTime(2024, 1, 1, 10, 1, 0).UtcKind();
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 115m, Volume = 15, Time = time2 }))
			candles.Add(c);

		var secondCandle = subscription.CurrentCandle as HeikinAshiCandleMessage;
		IsNotNull(secondCandle);

		// HA Open = (prevOpen + prevClose) / 2 = (100 + 105) / 2 = 102.5
		var expectedOpen = (firstOpen + firstClose) / 2;
		AreEqual(expectedOpen, secondCandle.OpenPrice, "HA Open should be average of prev Open and Close");
		AreEqual(15m, secondCandle.TotalVolume, "Second candle TotalVolume should be 15");
		AreEqual(1, secondCandle.TotalTicks, "Second candle TotalTicks should be 1");

		// The smoothed HA Open must stay inside the candle's range. The single raw tick is 115,
		// so HA Close and the raw High/Low are all 115. The canonical Heikin-Ashi contract is
		// HA-High = max(rawHigh, HA-Open, HA-Close) and HA-Low = min(rawLow, HA-Open, HA-Close),
		// which pulls Low down to 102.5 so that Low <= Open <= High holds. The engine sets HA-Open
		// without correcting High/Low, leaving High = Low = 115 and Open = 102.5 outside [Low, High],
		// so the assertions below fail today.
		(secondCandle.LowPrice <= secondCandle.OpenPrice).AssertTrue("HA Low should be <= HA Open");
		(secondCandle.OpenPrice <= secondCandle.HighPrice).AssertTrue("HA Open should be <= HA High");

		var haClose = secondCandle.ClosePrice;
		var expectedHigh = 115m.Max(expectedOpen).Max(haClose);
		var expectedLow = 115m.Min(expectedOpen).Min(haClose);
		secondCandle.HighPrice.AssertEqual(expectedHigh, "HA High should be max(rawHigh, HA Open, HA Close)");
		secondCandle.LowPrice.AssertEqual(expectedLow, "HA Low should be min(rawLow, HA Open, HA Close)");
	}

	/// <summary>
	/// HeikinAshiCandleBuilder: smoothed close price calculation.
	/// </summary>
	[TestMethod]
	public void HeikinAshiCandleBuilder_SmoothedClosePrice()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new HeikinAshiCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<HeikinAshiCandleMessage>(TimeSpan.FromMinutes(1)),
			}
		};

		var time = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		// Build candle with multiple prices
		var prices = new[] { 100m, 110m, 95m, 105m }; // O=100, H=110, L=95, regular C=105
		var volumes = new[] { 10m, 20m, 15m, 25m }; // Total = 70

		for (int i = 0; i < prices.Length; i++)
		{
			foreach (var c in builder.Process(subscription, new MockTransform { Price = prices[i], Volume = volumes[i], Time = time }))
			{ }
			time = time.AddSeconds(10);
		}

		var candle = subscription.CurrentCandle as HeikinAshiCandleMessage;
		IsNotNull(candle);

		// HA Close = (O + H + L + C) / 4. This is the first candle, so HA Open equals the raw
		// Open (100) and the running OHLC is O=100, H=110, L=95, C=105, giving exactly
		// (100 + 110 + 95 + 105) / 4 = 102.5 - a smoothed value, not the raw last price 105.
		candle.ClosePrice.AssertEqual(102.5m, "HA Close should be (O + H + L + C) / 4 = 102.5");
		AreEqual(70m, candle.TotalVolume, "TotalVolume should be 70");
		AreEqual(4, candle.TotalTicks, "TotalTicks should be 4");
		// HeikinAshi High = max(High, Open, Close), Low = min(Low, Open, Close)
		(candle.HighPrice >= candle.OpenPrice).AssertTrue("High should be >= Open");
		(candle.HighPrice >= candle.ClosePrice).AssertTrue("High should be >= Close");
		(candle.LowPrice <= candle.OpenPrice).AssertTrue("Low should be <= Open");
		(candle.LowPrice <= candle.ClosePrice).AssertTrue("Low should be <= Close");
	}

	/// <summary>
	/// The previous HA bar can move the displayed open beyond the entire raw interval.
	/// The next close must still average only that interval's actual trades.
	/// </summary>
	[TestMethod]
	public void HeikinAshiCandleBuilder_CloseUsesRawPricesAcrossGaps()
	{
		var builder = new HeikinAshiCandleBuilder(new MockExchangeInfoProvider());
		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<HeikinAshiCandleMessage>(TimeSpan.FromMinutes(1)),
			}
		};

		var start = new DateTime(2025, 12, 21, 0, 0, 0).UtcKind();
		CandleMessage Tick(int seconds, decimal price)
			=> builder.Process(subscription, new MockTransform { Time = start.AddSeconds(seconds), Price = price, Volume = 1m }).Last();

		Tick(0, 100m);
		var up = Tick(60, 120m);
		AreEqual(120m, up.ClosePrice);
		Tick(70, 130m);
		Tick(80, 110m);
		up = Tick(90, 124m);
		AreEqual(121m, up.ClosePrice);
		AreEqual(100m, up.OpenPrice);
		AreEqual(100m, up.LowPrice);
		AreEqual(130m, up.HighPrice);
		AreEqual(4m, up.TotalVolume);

		Tick(120, 90m);
		var down = Tick(130, 80m);
		AreEqual(110.5m, down.OpenPrice);
		AreEqual(110.5m, down.HighPrice);
		AreEqual(80m, down.LowPrice);
		AreEqual(85m, down.ClosePrice);
	}

	/// <summary>
	/// HeikinAshiCandleBuilder: time frame boundaries respected.
	/// </summary>
	[TestMethod]
	public void HeikinAshiCandleBuilder_TimeFrameBoundaries()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new HeikinAshiCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<HeikinAshiCandleMessage>(TimeSpan.FromMinutes(1)),
			}
		};

		var candles = new List<CandleMessage>();

		// Data spanning two minutes
		var time1 = new DateTime(2024, 1, 1, 10, 0, 30).UtcKind();
		var time2 = new DateTime(2024, 1, 1, 10, 1, 30).UtcKind();

		foreach (var c in builder.Process(subscription, new MockTransform { Price = 100m, Volume = 10, Time = time1 }))
			candles.Add(c);
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 110m, Volume = 20, Time = time2 }))
			candles.Add(c);

		var finishedCandles = candles.Where(c => c.State == CandleStates.Finished).ToList();

		// Get unique finished candles
		var uniqueFinished = finishedCandles
			.GroupBy(c => c.OpenTime)
			.Select(g => g.Last())
			.ToList();

		AreEqual(1, uniqueFinished.Count, "Should have exactly 1 finished candle");

		// Verify finished candle OHLCV (first minute: single tick at price 100)
		var finishedCandle = uniqueFinished[0] as HeikinAshiCandleMessage;
		IsNotNull(finishedCandle);
		AreEqual(100m, finishedCandle.OpenPrice, "Finished candle Open should be 100");
		AreEqual(100m, finishedCandle.HighPrice, "Finished candle High should be 100");
		AreEqual(100m, finishedCandle.LowPrice, "Finished candle Low should be 100");
		AreEqual(10m, finishedCandle.TotalVolume, "Finished candle TotalVolume should be 10");
		AreEqual(1, finishedCandle.TotalTicks, "Finished candle TotalTicks should be 1");

		// Verify current (active) candle (second minute: tick at price 110)
		var currentCandle = subscription.CurrentCandle as HeikinAshiCandleMessage;
		IsNotNull(currentCandle);
		AreEqual(CandleStates.Active, currentCandle.State, "Current candle should be Active");
		AreEqual(20m, currentCandle.TotalVolume, "Current candle TotalVolume should be 20");
		AreEqual(1, currentCandle.TotalTicks, "Current candle TotalTicks should be 1");
	}

	#endregion

	#region TimeFrameCandleBuilder Tests

	/// <summary>
	/// TimeFrameCandleBuilder: candle opens at time frame boundary.
	/// </summary>
	[TestMethod]
	public void TimeFrameCandleBuilder_CandleOpensAtBoundary()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new TimeFrameCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = TimeSpan.FromMinutes(5).TimeFrame(),
			}
		};

		// Data at 10:03:45 should create candle opening at 10:00:00
		var dataTime = new DateTime(2024, 1, 1, 10, 3, 45).UtcKind();

		var result = builder.Process(subscription, new MockTransform { Price = 100m, Volume = 50m, Time = dataTime }).ToList();

		AreEqual(1, result.Count);
		var candle = result[0] as TimeFrameCandleMessage;
		IsNotNull(candle);
		AreEqual(new DateTime(2024, 1, 1, 10, 0, 0).UtcKind(), candle.OpenTime);
		// Single tick: O=H=L=C
		AreEqual(100m, candle.OpenPrice, "Open should be 100");
		AreEqual(100m, candle.HighPrice, "High should be 100");
		AreEqual(100m, candle.LowPrice, "Low should be 100");
		AreEqual(100m, candle.ClosePrice, "Close should be 100");
		AreEqual(50m, candle.TotalVolume, "TotalVolume should be 50");
		AreEqual(1, candle.TotalTicks, "TotalTicks should be 1");
	}

	/// <summary>
	/// TimeFrameCandleBuilder: data before candle boundary ignored.
	/// </summary>
	[TestMethod]
	public void TimeFrameCandleBuilder_DataBeforeBoundary_Ignored()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new TimeFrameCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = TimeSpan.FromMinutes(5).TimeFrame(),
			}
		};

		// First, create candle at 10:02
		var time1 = new DateTime(2024, 1, 1, 10, 2, 0).UtcKind();
		builder.Process(subscription, new MockTransform { Price = 100m, Volume = 10, Time = time1 }).ToList();

		// Now send data with earlier time (before candle's OpenTime)
		var earlyTime = new DateTime(2024, 1, 1, 9, 58, 0).UtcKind();
		var result = builder.Process(subscription, new MockTransform { Price = 50m, Volume = 10, Time = earlyTime }).ToList();

		// A tick belonging to an already passed period cannot close the period being built:
		// whatever is done with the stale tick, the 10:00 candle stays open and untouched by it.
		result.Any(c => c.OpenTime == new DateTime(2024, 1, 1, 10, 0, 0).UtcKind())
			.AssertFalse("the current period must not be finished by a tick from the past");

		var current = subscription.CurrentCandle as TimeFrameCandleMessage;
		IsNotNull(current);
		AreEqual(new DateTime(2024, 1, 1, 10, 0, 0).UtcKind(), current.OpenTime, "the candle being built must not move back in time");
		AreEqual(100m, current.ClosePrice, "a tick from a passed period is not the close of the current one");
	}

	/// <summary>
	/// TimeFrameCandleBuilder: multiple data points update same candle.
	/// </summary>
	[TestMethod]
	public void TimeFrameCandleBuilder_MultiplePointsUpdateSameCandle()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new TimeFrameCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = TimeSpan.FromMinutes(5).TimeFrame(),
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		// Multiple points within same 5-min candle
		var prices = new[] { 100m, 105m, 95m, 102m };
		var seconds = new[] { 0, 60, 120, 180 };

		for (int i = 0; i < prices.Length; i++)
		{
			builder.Process(subscription, new MockTransform
			{
				Price = prices[i],
				Volume = 10,
				Time = baseTime.AddSeconds(seconds[i])
			}).ToList();
		}

		var candle = subscription.CurrentCandle as TimeFrameCandleMessage;
		IsNotNull(candle);
		AreEqual(100m, candle.OpenPrice, "Open should be first price");
		AreEqual(105m, candle.HighPrice, "High should be max price");
		AreEqual(95m, candle.LowPrice, "Low should be min price");
		AreEqual(102m, candle.ClosePrice, "Close should be last price");
		AreEqual(4, candle.TotalTicks, "Should have 4 ticks");
	}

	/// <summary>
	/// TimeFrameCandleBuilder: a tick from a passed period does not make the current period be delivered twice.
	/// </summary>
	[TestMethod]
	public void TimeFrameCandleBuilder_PastTick_DoesNotEmitPeriodTwice()
	{
		// A period is closed once and carries every tick that belongs to it; a stale tick arriving
		// in the middle must not close 10:00 early and let the next tick open 10:00 again.
		var provider = new MockExchangeInfoProvider();
		var builder = new TimeFrameCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = TimeSpan.FromMinutes(1).TimeFrame(),
			}
		};

		var emitted = new List<CandleMessage>();

		void process(decimal price, DateTime time)
		{
			// the builder yields the same instance again and again, so keep a copy of each state
			foreach (var c in builder.Process(subscription, new MockTransform { Price = price, Volume = 10, Time = time }))
				emitted.Add(c.TypedClone());
		}

		var open = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		process(100m, open.AddSeconds(30));
		process(50m, open.AddSeconds(-30));  // tick from the previous period, out of order
		process(101m, open.AddSeconds(45));
		process(102m, open.AddMinutes(1).AddSeconds(10));

		var finished10 = emitted
			.Where(c => c.State == CandleStates.Finished && c.OpenTime == open)
			.ToList();

		AreEqual(1, finished10.Count, "the 10:00 period must be finished exactly once");
		AreEqual(100m, finished10[0].OpenPrice, "Open is the first tick of the period");
		AreEqual(101m, finished10[0].ClosePrice, "Close is the last tick of the period");
		AreEqual(2, finished10[0].TotalTicks, "both 10:00 ticks belong to the same candle");
	}

	/// <summary>
	/// TimeFrameCandleBuilder: <see cref="TimeFrameCandleBuilder.GenerateEmptyCandles"/> produces the periods without trades.
	/// </summary>
	[TestMethod]
	public void TimeFrameCandleBuilder_GenerateEmptyCandles_FillsSkippedPeriods()
	{
		// GenerateEmptyCandles is on by default and promises candles for periods with no trades,
		// so a gap between two ticks must still deliver the periods in between.
		var provider = new MockExchangeInfoProvider();
		var builder = new TimeFrameCandleBuilder(provider);

		builder.GenerateEmptyCandles.AssertTrue("empty candles are generated by default");

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = TimeSpan.FromMinutes(1).TimeFrame(),
			}
		};

		var open = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();
		var emitted = new List<CandleMessage>();

		emitted.AddRange(builder.Process(subscription, new MockTransform { Price = 100m, Volume = 10, Time = open.AddSeconds(10) }).Select(c => c.TypedClone()));
		emitted.AddRange(builder.Process(subscription, new MockTransform { Price = 101m, Volume = 10, Time = open.AddMinutes(3).AddSeconds(10) }).Select(c => c.TypedClone()));

		var openTimes = emitted.Select(c => c.OpenTime).Distinct().ToList();

		openTimes.Contains(open.AddMinutes(1)).AssertTrue("the 10:01 period had no trades and must be delivered as an empty candle");
		openTimes.Contains(open.AddMinutes(2)).AssertTrue("the 10:02 period had no trades and must be delivered as an empty candle");
	}

	/// <summary>
	/// TimeFrameCandleBuilder: with <see cref="TimeFrameCandleBuilder.GenerateEmptyCandles"/> off the periods without trades are skipped.
	/// </summary>
	[TestMethod]
	public void TimeFrameCandleBuilder_GenerateEmptyCandles_Disabled_SkipsPeriods()
	{
		// The other half of the same setting: turned off, nothing is invented for periods without trades.
		var provider = new MockExchangeInfoProvider();
		var builder = new TimeFrameCandleBuilder(provider) { GenerateEmptyCandles = false };

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = TimeSpan.FromMinutes(1).TimeFrame(),
			}
		};

		var open = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();
		var emitted = new List<CandleMessage>();

		emitted.AddRange(builder.Process(subscription, new MockTransform { Price = 100m, Volume = 10, Time = open.AddSeconds(10) }).Select(c => c.TypedClone()));
		emitted.AddRange(builder.Process(subscription, new MockTransform { Price = 101m, Volume = 10, Time = open.AddMinutes(3).AddSeconds(10) }).Select(c => c.TypedClone()));

		var openTimes = emitted.Select(c => c.OpenTime).Distinct().ToList();

		openTimes.Contains(open.AddMinutes(1)).AssertFalse("nothing must be invented for a period without trades");
		openTimes.Contains(open.AddMinutes(2)).AssertFalse("nothing must be invented for a period without trades");
	}

	/// <summary>
	/// TimeFrameCandleBuilder: the builder offers no setting it cannot honour.
	/// </summary>
	/// <remarks>
	/// A public settable option is a promise: set it and the builder behaves differently. The one named
	/// Timeout promised to close an unfinished candle a given shift past the period end, and the timer
	/// that did it worked off a Connector and a CandleSeries. A builder reaches neither today: it is a
	/// stateless instance registered once in <see cref="CandleBuilderProvider"/> and shared by every
	/// subscription, and it is only ever entered from <see cref="ICandleBuilder.Process"/>, whose
	/// incoming value is its only notion of time - a period in which nothing arrives never enters the
	/// builder at all. Delivering periods without trades is what <see cref="TimeFrameCandleBuilder.GenerateEmptyCandles"/>
	/// does, and nothing in the library reads Timeout. A value that is accepted, validated, stored and
	/// round-tripped while changing nothing is worse than no setting at all, so the promise is kept by
	/// removing it.
	/// </remarks>
	[TestMethod]
	public void TimeFrameCandleBuilder_HasNoTimeoutSetting()
	{
		var dead = typeof(TimeFrameCandleBuilder)
			.GetMember("Timeout", BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy)
			.Select(m => $"{m.MemberType} {m.DeclaringType.Name}.{m.Name}")
			.ToArray();

		AreEqual(0, dead.Length, $"TimeFrameCandleBuilder still offers a setting nothing acts on: {string.Join(", ", dead)}.");
	}

	#endregion

	#region OHLCV Value Verification Tests

	/// <summary>
	/// Verifies that TimeFrameCandle correctly calculates OHLCV values across multiple ticks.
	/// </summary>
	[TestMethod]
	public void TimeFrameCandleBuilder_VerifyOHLCV_MultipleTicks()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new TimeFrameCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = TimeSpan.FromMinutes(5).TimeFrame(),
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		// Ticks with known values: O=100, H=115, L=90, C=108, V=350
		var ticks = new[]
		{
			(Price: 100m, Volume: 50m, Seconds: 0),    // Open
			(Price: 105m, Volume: 60m, Seconds: 30),
			(Price: 115m, Volume: 70m, Seconds: 60),   // High
			(Price: 110m, Volume: 40m, Seconds: 90),
			(Price: 90m, Volume: 80m, Seconds: 120),   // Low
			(Price: 108m, Volume: 50m, Seconds: 150),  // Close
		};

		foreach (var tick in ticks)
		{
			builder.Process(subscription, new MockTransform
			{
				Price = tick.Price,
				Volume = tick.Volume,
				Time = baseTime.AddSeconds(tick.Seconds)
			}).ToList();
		}

		var candle = subscription.CurrentCandle as TimeFrameCandleMessage;
		IsNotNull(candle);
		AreEqual(100m, candle.OpenPrice, "Open should be first price (100)");
		AreEqual(115m, candle.HighPrice, "High should be maximum price (115)");
		AreEqual(90m, candle.LowPrice, "Low should be minimum price (90)");
		AreEqual(108m, candle.ClosePrice, "Close should be last price (108)");
		AreEqual(350m, candle.TotalVolume, "TotalVolume should be sum of all volumes (350)");
		AreEqual(6, candle.TotalTicks, "TotalTicks should be 6");
	}

	/// <summary>
	/// Verifies TickCandle OHLCV values after accumulating ticks.
	/// </summary>
	[TestMethod]
	public void TickCandleBuilder_VerifyOHLCV_AfterMultipleTicks()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new TickCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<TickCandleMessage>(10), // 10 ticks per candle
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		// 5 ticks within one candle (less than 10)
		var prices = new[] { 100m, 102m, 98m, 105m, 101m }; // O=100, H=105, L=98, C=101
		var volumes = new[] { 10m, 20m, 15m, 25m, 30m }; // Total=100

		for (int i = 0; i < prices.Length; i++)
		{
			builder.Process(subscription, new MockTransform
			{
				Price = prices[i],
				Volume = volumes[i],
				Time = baseTime.AddSeconds(i)
			}).ToList();
		}

		var candle = subscription.CurrentCandle as TickCandleMessage;
		IsNotNull(candle);
		AreEqual(100m, candle.OpenPrice, "Open should be 100");
		AreEqual(105m, candle.HighPrice, "High should be 105");
		AreEqual(98m, candle.LowPrice, "Low should be 98");
		AreEqual(101m, candle.ClosePrice, "Close should be 101");
		AreEqual(100m, candle.TotalVolume, "TotalVolume should be 100");
		AreEqual(5, candle.TotalTicks, "TotalTicks should be 5");
	}

	/// <summary>
	/// Verifies VolumeCandle OHLCV values.
	/// </summary>
	[TestMethod]
	public void VolumeCandleBuilder_VerifyOHLCV_AfterMultipleTicks()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new VolumeCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<VolumeCandleMessage>(1000m), // Large so we stay in one candle
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		// Ticks: O=50, H=60, L=40, C=55, V=200
		var ticks = new[]
		{
			(Price: 50m, Volume: 40m),   // Open
			(Price: 60m, Volume: 30m),   // High
			(Price: 40m, Volume: 50m),   // Low
			(Price: 55m, Volume: 80m),   // Close
		};

		for (int i = 0; i < ticks.Length; i++)
		{
			builder.Process(subscription, new MockTransform
			{
				Price = ticks[i].Price,
				Volume = ticks[i].Volume,
				Time = baseTime.AddSeconds(i)
			}).ToList();
		}

		var candle = subscription.CurrentCandle as VolumeCandleMessage;
		IsNotNull(candle);
		AreEqual(50m, candle.OpenPrice, "Open should be 50");
		AreEqual(60m, candle.HighPrice, "High should be 60");
		AreEqual(40m, candle.LowPrice, "Low should be 40");
		AreEqual(55m, candle.ClosePrice, "Close should be 55");
		AreEqual(200m, candle.TotalVolume, "TotalVolume should be 200");
		AreEqual(4, candle.TotalTicks, "TotalTicks should be 4");
	}

	/// <summary>
	/// Verifies RangeCandle OHLCV values.
	/// </summary>
	[TestMethod]
	public void RangeCandleBuilder_VerifyOHLCV_WithinRange()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new RangeCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RangeCandleMessage>(new Unit(50m)), // Large range
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		// Ticks: O=100, H=120, L=95, C=110
		var ticks = new[]
		{
			(Price: 100m, Volume: 10m),  // Open
			(Price: 120m, Volume: 20m),  // High
			(Price: 95m, Volume: 30m),   // Low
			(Price: 110m, Volume: 40m),  // Close
		};

		for (int i = 0; i < ticks.Length; i++)
		{
			builder.Process(subscription, new MockTransform
			{
				Price = ticks[i].Price,
				Volume = ticks[i].Volume,
				Time = baseTime.AddSeconds(i)
			}).ToList();
		}

		var candle = subscription.CurrentCandle as RangeCandleMessage;
		IsNotNull(candle);
		AreEqual(100m, candle.OpenPrice, "Open should be 100");
		AreEqual(120m, candle.HighPrice, "High should be 120");
		AreEqual(95m, candle.LowPrice, "Low should be 95");
		AreEqual(110m, candle.ClosePrice, "Close should be 110");
		AreEqual(100m, candle.TotalVolume, "TotalVolume should be 100");
		AreEqual(4, candle.TotalTicks, "TotalTicks should be 4");
	}

	/// <summary>
	/// Verifies that OHLCV values are correct for finished Renko brick.
	/// </summary>
	[TestMethod]
	public void RenkoCandleBuilder_VerifyFinishedBrick_OHLCV()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new RenkoCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RenkoCandleMessage>(new Unit(10m)),
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();
		var candles = new List<CandleMessage>();

		// First price establishes baseline
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 100m, Volume = 50m, Time = baseTime }))
			candles.Add(c);

		// Move up to trigger finished bricks: 100 -> 125 (multiple boxes)
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 125m, Volume = 60m, Time = baseTime.AddSeconds(1) }))
			candles.Add(c);

		var boxSize = 10m;

		// The same candle object is yielded first as Active and later mutated to Finished,
		// so it appears multiple times in the list by reference. Deduplicate by reference
		// identity (CandleMessage does not override Equals, so Distinct uses reference equality)
		// before counting. The move 100->125 with box size 10 is floor(25/10) = 2 completed
		// bricks (100->110, 110->120) plus the still-active partial brick 120->125.
		var finishedBricks = candles
			.Where(c => c.State == CandleStates.Finished)
			.Distinct()
			.Cast<RenkoCandleMessage>()
			.ToList();

		finishedBricks.Count.AssertEqual(2, "Should have 2 finished bricks from 100->125 with box size 10");

		// Canonical Renko contract: every finished brick spans exactly one box, carries at
		// least one tick and a positive volume, and is contiguous with the next brick
		// (next.Open == prev.Close). Intermediate bricks produced by the engine are degenerate
		// (O=H=L=C=openPrice, TotalTicks=null, TotalVolume=0), so these assertions fail today.
		for (var i = 0; i < finishedBricks.Count; i++)
		{
			var brick = finishedBricks[i];

			// High should be >= max(Open, Close), Low should be <= min(Open, Close).
			(brick.HighPrice >= brick.OpenPrice).AssertTrue("High should be >= Open");
			(brick.HighPrice >= brick.ClosePrice).AssertTrue("High should be >= Close");
			(brick.LowPrice <= brick.OpenPrice).AssertTrue("Low should be <= Open");
			(brick.LowPrice <= brick.ClosePrice).AssertTrue("Low should be <= Close");

			// Each finished brick must span exactly one box.
			((brick.ClosePrice - brick.OpenPrice).Abs()).AssertEqual(boxSize, "Finished brick height should equal box size");

			// Every finished brick must carry the tick(s) and volume that drove the move.
			(brick.TotalTicks >= 1).AssertTrue("Each finished brick should have at least 1 tick");
			(brick.TotalVolume > 0).AssertTrue("Each finished brick should have positive volume");

			// Bricks must be contiguous: the next brick opens where the previous one closed.
			if (i > 0)
				brick.OpenPrice.AssertEqual(finishedBricks[i - 1].ClosePrice, "Brick Open should equal previous brick Close");
		}
	}

	/// <summary>
	/// Verifies OHLCV values in a finished candle (crossing time boundary).
	/// </summary>
	[TestMethod]
	public void TimeFrameCandleBuilder_VerifyOHLCV_FinishedCandle()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new TimeFrameCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = TimeSpan.FromMinutes(1).TimeFrame(),
			}
		};

		var candles = new List<CandleMessage>();

		// First minute: 10:00-10:01, O=100, H=110, L=95, C=105
		var time1 = new DateTime(2024, 1, 1, 10, 0, 5).UtcKind();
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 100m, Volume = 10m, Time = time1 }))
			candles.Add(c);
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 110m, Volume = 20m, Time = time1.AddSeconds(15) }))
			candles.Add(c);
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 95m, Volume = 30m, Time = time1.AddSeconds(30) }))
			candles.Add(c);
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 105m, Volume = 40m, Time = time1.AddSeconds(45) }))
			candles.Add(c);

		// New tick in next minute triggers finish of first candle
		var time2 = new DateTime(2024, 1, 1, 10, 1, 5).UtcKind();
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 108m, Volume = 15m, Time = time2 }))
			candles.Add(c);

		// Find the finished candle from the first minute
		var finished = candles.Where(c => c.State == CandleStates.Finished).ToList();
		finished.Count.AssertEqual(5, "Should have 5 candle messages with Finished state (same candle updated in place)");

		// The finished candle should be for the first minute (10:00)
		var finishedCandle = finished.OfType<TimeFrameCandleMessage>()
			.FirstOrDefault(c => c.OpenTime == new DateTime(2024, 1, 1, 10, 0, 0).UtcKind());
		IsNotNull(finishedCandle, "Finished candle for 10:00 should exist");
		AreEqual(100m, finishedCandle.OpenPrice, "Finished candle Open should be 100");
		AreEqual(110m, finishedCandle.HighPrice, "Finished candle High should be 110");
		AreEqual(95m, finishedCandle.LowPrice, "Finished candle Low should be 95");
		AreEqual(105m, finishedCandle.ClosePrice, "Finished candle Close should be 105");
		AreEqual(100m, finishedCandle.TotalVolume, "Finished candle Volume should be 100");
		AreEqual(4, finishedCandle.TotalTicks, "Finished candle TotalTicks should be 4");
	}

	#endregion

	#region VolumeProfile Tests

	/// <summary>
	/// VolumeProfile: price levels are tracked when IsCalcVolumeProfile is enabled.
	/// </summary>
	[TestMethod]
	public void TimeFrameCandleBuilder_VolumeProfile_TracksLevels()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new TimeFrameCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = TimeSpan.FromMinutes(5).TimeFrame(),
				IsCalcVolumeProfile = true, // Enable volume profile
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		// Multiple ticks at different price levels
		var ticks = new[]
		{
			(Price: 100m, Volume: 50m, Side: Sides.Buy),
			(Price: 100m, Volume: 30m, Side: Sides.Sell),
			(Price: 101m, Volume: 40m, Side: Sides.Buy),
			(Price: 102m, Volume: 60m, Side: Sides.Buy),
			(Price: 102m, Volume: 20m, Side: Sides.Sell),
		};

		for (int i = 0; i < ticks.Length; i++)
		{
			builder.Process(subscription, new MockTransform
			{
				Price = ticks[i].Price,
				Volume = ticks[i].Volume,
				Side = ticks[i].Side,
				Time = baseTime.AddSeconds(i * 10)
			}).ToList();
		}

		var candle = subscription.CurrentCandle;
		IsNotNull(candle);
		IsNotNull(candle.PriceLevels, "PriceLevels should be set when IsCalcVolumeProfile is true");

		var levels = candle.PriceLevels.ToList();
		(levels.Count >= 3).AssertTrue("Should have at least 3 price levels (100, 101, 102)");

		// Verify level at price 100: 50 buy + 30 sell = 80 total
		var level100 = levels.FirstOrDefault(l => l.Price == 100m);
		(level100.Price > 0).AssertTrue("Level at 100 should exist");
		AreEqual(50m, level100.BuyVolume, "Level 100 BuyVolume should be 50");
		AreEqual(30m, level100.SellVolume, "Level 100 SellVolume should be 30");

		// Verify level at price 102: 60 buy + 20 sell = 80 total
		var level102 = levels.FirstOrDefault(l => l.Price == 102m);
		(level102.Price > 0).AssertTrue("Level at 102 should exist");
		AreEqual(60m, level102.BuyVolume, "Level 102 BuyVolume should be 60");
		AreEqual(20m, level102.SellVolume, "Level 102 SellVolume should be 20");
	}

	/// <summary>
	/// VolumeProfile: not calculated when IsCalcVolumeProfile is false.
	/// </summary>
	[TestMethod]
	public void TimeFrameCandleBuilder_VolumeProfile_NotCalculatedWhenDisabled()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new TimeFrameCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = TimeSpan.FromMinutes(5).TimeFrame(),
				IsCalcVolumeProfile = false, // Disabled (default)
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		builder.Process(subscription, new MockTransform
		{
			Price = 100m,
			Volume = 50m,
			Side = Sides.Buy,
			Time = baseTime
		}).ToList();

		var candle = subscription.CurrentCandle;
		IsNotNull(candle);
		IsNull(candle.PriceLevels, "PriceLevels should be null when IsCalcVolumeProfile is false");
		IsNull(subscription.VolumeProfile, "VolumeProfile should not be created when disabled");
	}

	/// <summary>
	/// VolumeProfile: accumulates same price level correctly.
	/// </summary>
	[TestMethod]
	public void VolumeProfileBuilder_AccumulatesSamePriceLevel()
	{
		var profile = new VolumeProfileBuilder();

		// Multiple updates at same price
		profile.Update(100m, 10m, Sides.Buy);
		profile.Update(100m, 20m, Sides.Buy);
		profile.Update(100m, 15m, Sides.Sell);

		var levels = profile.PriceLevels.ToList();
		AreEqual(1, levels.Count, "Should have only 1 level at price 100");

		var level = levels.First();
		AreEqual(100m, level.Price, "Price should be 100");
		AreEqual(30m, level.BuyVolume, "BuyVolume should be 10 + 20 = 30");
		AreEqual(15m, level.SellVolume, "SellVolume should be 15");
		AreEqual(45m, level.TotalVolume, "TotalVolume should be 30 + 15 = 45");
	}

	/// <summary>
	/// VolumeProfile: tracks multiple price levels.
	/// </summary>
	[TestMethod]
	public void VolumeProfileBuilder_TracksMultiplePriceLevels()
	{
		var profile = new VolumeProfileBuilder();

		profile.Update(100m, 50m, Sides.Buy);
		profile.Update(101m, 30m, Sides.Sell);
		profile.Update(102m, 40m, Sides.Buy);

		var levels = profile.PriceLevels.ToList();
		AreEqual(3, levels.Count, "Should have 3 price levels");

		levels.Count(l => l.Price == 100m).AssertEqual(1, "Should have level at 100");
		levels.Count(l => l.Price == 101m).AssertEqual(1, "Should have level at 101");
		levels.Count(l => l.Price == 102m).AssertEqual(1, "Should have level at 102");
	}

	/// <summary>
	/// VolumeProfile: PoC (Point of Control) calculated correctly.
	/// </summary>
	[TestMethod]
	public void VolumeProfileBuilder_CalculatesPoC()
	{
		var profile = new VolumeProfileBuilder();

		// Price 100: total 30, Price 101: total 80 (highest), Price 102: total 50
		profile.Update(100m, 20m, Sides.Buy);
		profile.Update(100m, 10m, Sides.Sell);
		profile.Update(101m, 50m, Sides.Buy);
		profile.Update(101m, 30m, Sides.Sell);
		profile.Update(102m, 30m, Sides.Buy);
		profile.Update(102m, 20m, Sides.Sell);

		profile.Calculate();

		AreEqual(101m, profile.PoC.Price, "PoC should be at price 101 (highest volume)");
	}

	/// <summary>
	/// VolumeProfile: new candle resets profile.
	/// </summary>
	[TestMethod]
	public void TimeFrameCandleBuilder_VolumeProfile_ResetOnNewCandle()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new TimeFrameCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = TimeSpan.FromMinutes(1).TimeFrame(),
				IsCalcVolumeProfile = true,
			}
		};

		var candles = new List<CandleMessage>();

		// First minute
		var time1 = new DateTime(2024, 1, 1, 10, 0, 30).UtcKind();
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 100m, Volume = 50m, Side = Sides.Buy, Time = time1 }))
			candles.Add(c);

		var firstProfile = subscription.VolumeProfile;
		IsNotNull(firstProfile);

		// Second minute - should reset profile
		var time2 = new DateTime(2024, 1, 1, 10, 1, 30).UtcKind();
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 105m, Volume = 30m, Side = Sides.Buy, Time = time2 }))
			candles.Add(c);

		// Profile should be different instance (reset for new candle)
		var secondProfile = subscription.VolumeProfile;
		IsNotNull(secondProfile);

		// New candle should have its own profile starting fresh
		var newCandle = subscription.CurrentCandle;
		IsNotNull(newCandle.PriceLevels);

		var levels = newCandle.PriceLevels.ToList();
		// Should only have level at 105 (new candle's price)
		AreEqual(1, levels.Count, "New candle should have its own profile with 1 level");
		AreEqual(105m, levels.First().Price, "New candle's profile should start at 105");
	}

	/// <summary>
	/// VolumeProfile: works with VolumeCandleBuilder.
	/// </summary>
	[TestMethod]
	public void VolumeCandleBuilder_VolumeProfile_TracksLevels()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new VolumeCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<VolumeCandleMessage>(1000m),
				IsCalcVolumeProfile = true,
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		builder.Process(subscription, new MockTransform { Price = 50m, Volume = 100m, Side = Sides.Buy, Time = baseTime }).ToList();
		builder.Process(subscription, new MockTransform { Price = 51m, Volume = 150m, Side = Sides.Sell, Time = baseTime.AddSeconds(1) }).ToList();
		builder.Process(subscription, new MockTransform { Price = 50m, Volume = 50m, Side = Sides.Buy, Time = baseTime.AddSeconds(2) }).ToList();

		var candle = subscription.CurrentCandle;
		IsNotNull(candle.PriceLevels);

		var levels = candle.PriceLevels.ToList();
		AreEqual(2, levels.Count, "Should have 2 price levels (50 and 51)");

		var level50 = levels.First(l => l.Price == 50m);
		AreEqual(150m, level50.BuyVolume, "Level 50 BuyVolume should be 100 + 50 = 150");

		var level51 = levels.First(l => l.Price == 51m);
		AreEqual(150m, level51.SellVolume, "Level 51 SellVolume should be 150");
	}

	/// <summary>
	/// VolumeProfile + Renko: a tick's volume must be counted exactly once across the
	/// produced volume profiles, even when a single tick triggers a multi-box move.
	/// </summary>
	[TestMethod]
	[Timeout(5_000, CooperativeCancellation = true)]
	public void RenkoCandleBuilder_VolumeProfile_MultiBoxMove_CountsVolumeOnce()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new RenkoCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<RenkoCandleMessage>(new Unit(10m)), // 10 point brick size
				IsCalcVolumeProfile = true, // Enable volume profile
			}
		};

		var baseTime = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();
		var candles = new List<CandleMessage>();

		// First tick establishes the baseline at 100.
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 100m, Volume = 50m, Side = Sides.Buy, Time = baseTime }))
			candles.Add(c);

		// Single tick triggers a multi-box move: 100 -> 125 with box size 10 is floor(25/10) = 2
		// finished bricks (100->110, 110->120) plus the still-active partial 120->125.
		foreach (var c in builder.Process(subscription, new MockTransform { Price = 125m, Volume = 60m, Side = Sides.Buy, Time = baseTime.AddSeconds(1) }))
			candles.Add(c);

		// Total volume actually fed across both ticks.
		var fedVolume = 50m + 60m;

		// Each yielded candle carries its own VolumeProfile via PriceLevels (a fresh profile is
		// created per brick). The same candle object is yielded multiple times by reference, so
		// deduplicate by reference identity before summing to avoid double-reading one profile.
		var profileVolume = candles
			.Distinct()
			.Where(c => c.PriceLevels != null)
			.SelectMany(c => c.PriceLevels)
			.Sum(l => l.BuyVolume + l.SellVolume);

		// Canonical contract: a tick's volume is counted exactly once in the profile, so the sum
		// over every produced profile level must equal the total fed tick volume. The engine calls
		// VolumeProfile.Update once per finished brick (CandleBuilder.cs:836) and once more at the
		// end (CandleBuilder.cs:859), so the second tick's volume is multi-counted and this assert
		// goes red until the over-counting is fixed.
		profileVolume.AssertEqual(fedVolume, "Volume profile total must equal the fed tick volume (counted once)");
	}

	#endregion

	#region Base CandleBuilder Tests

	/// <summary>
	/// AddVolume: buy side volume tracking.
	/// </summary>
	[TestMethod]
	public void CandleBuilder_AddVolume_BuySide()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new VolumeCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<VolumeCandleMessage>(1000m),
			}
		};

		var transform = new MockTransform
		{
			Price = 100m,
			Volume = 50m,
			Time = DateTime.UtcNow,
			Side = Sides.Buy
		};

		builder.Process(subscription, transform).ToList();

		var candle = subscription.CurrentCandle as VolumeCandleMessage;
		IsNotNull(candle);
		AreEqual(50m, candle.BuyVolume, "Buy volume should be tracked");
		AreEqual(50m, candle.RelativeVolume, "Relative volume should be +50 for buy");
	}

	/// <summary>
	/// AddVolume: sell side volume tracking.
	/// </summary>
	[TestMethod]
	public void CandleBuilder_AddVolume_SellSide()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new VolumeCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<VolumeCandleMessage>(1000m),
			}
		};

		var transform = new MockTransform
		{
			Price = 100m,
			Volume = 50m,
			Time = DateTime.UtcNow,
			Side = Sides.Sell
		};

		builder.Process(subscription, transform).ToList();

		var candle = subscription.CurrentCandle as VolumeCandleMessage;
		IsNotNull(candle);
		AreEqual(50m, candle.SellVolume, "Sell volume should be tracked");
		AreEqual(-50m, candle.RelativeVolume, "Relative volume should be -50 for sell");
	}

	/// <summary>
	/// AddVolume: mixed buy/sell volume tracking.
	/// </summary>
	[TestMethod]
	public void CandleBuilder_AddVolume_MixedBuySell()
	{
		var provider = new MockExchangeInfoProvider();
		var builder = new VolumeCandleBuilder(provider);

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<VolumeCandleMessage>(1000m),
			}
		};

		var time = DateTime.UtcNow;

		// Buy 100
		builder.Process(subscription, new MockTransform { Price = 100m, Volume = 100m, Time = time, Side = Sides.Buy }).ToList();
		// Sell 60
		builder.Process(subscription, new MockTransform { Price = 101m, Volume = 60m, Time = time.AddSeconds(1), Side = Sides.Sell }).ToList();
		// Buy 40
		builder.Process(subscription, new MockTransform { Price = 102m, Volume = 40m, Time = time.AddSeconds(2), Side = Sides.Buy }).ToList();

		var candle = subscription.CurrentCandle as VolumeCandleMessage;
		IsNotNull(candle);
		AreEqual(140m, candle.BuyVolume, "Buy volume: 100 + 40 = 140");
		AreEqual(60m, candle.SellVolume, "Sell volume: 60");
		AreEqual(200m, candle.TotalVolume, "Total: 100 + 60 + 40 = 200");
		AreEqual(80m, candle.RelativeVolume, "Relative: 140 - 60 = 80");
	}

	#endregion

	#region Custom Candle Builder Tests

	/// <summary>
	/// Custom candle message that closes after N ticks with median price.
	/// </summary>
	private class MedianPriceCandleMessage : TypedCandleMessage<int>
	{
		public MedianPriceCandleMessage()
			: base(MessageTypes.CandleTick, default)
		{
		}

		public List<decimal> Prices { get; } = [];

		public decimal MedianPrice => Prices.Count == 0 ? 0 : Prices.OrderBy(p => p).ElementAt(Prices.Count / 2);

		public override Message Clone()
		{
			var clone = (MedianPriceCandleMessage)CopyTo(new MedianPriceCandleMessage());
			clone.Prices.AddRange(Prices);
			return clone;
		}
	}

	/// <summary>
	/// Custom candle builder that calculates median price.
	/// </summary>
	private class MedianPriceCandleBuilder(IExchangeInfoProvider exchangeInfoProvider) : CandleBuilder<MedianPriceCandleMessage>(exchangeInfoProvider)
	{
		protected override MedianPriceCandleMessage CreateCandle(ICandleBuilderSubscription subscription, ICandleBuilderValueTransform transform)
		{
			var time = transform.Time;

			var candle = FirstInitCandle(subscription, new()
			{
				TypedArg = subscription.Message.GetArg<int>(),
				OpenTime = time,
				CloseTime = time,
				HighTime = time,
				LowTime = time,
			}, transform);

			// FirstInitCandle doesn't call UpdateCandle, so add the first price manually
			candle.Prices.Add(transform.Price);

			return candle;
		}

		protected override bool IsCandleFinishedBeforeChange(ICandleBuilderSubscription subscription, MedianPriceCandleMessage candle, ICandleBuilderValueTransform transform)
		{
			return candle.TotalTicks != null && candle.TotalTicks.Value >= candle.TypedArg;
		}

		protected override void UpdateCandle(ICandleBuilderSubscription subscription, MedianPriceCandleMessage candle, ICandleBuilderValueTransform transform)
		{
			base.UpdateCandle(subscription, candle, transform);

			candle.Prices.Add(transform.Price);
		}
	}

	[TestMethod]
	public void CustomCandleBuilder_RegisterAndProcess()
	{
		var provider = new CandleBuilderProvider(new MockExchangeInfoProvider());

		// Register custom builder
		var customBuilder = new MedianPriceCandleBuilder(new MockExchangeInfoProvider());
		provider.Register(customBuilder);

		// Verify registration
		provider.IsRegistered(typeof(MedianPriceCandleMessage)).AssertTrue();

		var builder = provider.Get(typeof(MedianPriceCandleMessage));
		builder.AssertEqual(customBuilder);
	}

	[TestMethod]
	public void CustomCandleBuilder_ProcessesTicks()
	{
		var builder = new MedianPriceCandleBuilder(new MockExchangeInfoProvider());

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<MedianPriceCandleMessage>(5), // Close after 5 ticks
			}
		};

		var candles = new List<CandleMessage>();
		var time = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		// Send 6 ticks with prices: 100, 110, 90, 105, 95, 200
		// First 5 ticks form finished candle, 6th tick triggers finish check
		// Sorted first 5: 90, 95, 100, 105, 110 -> median = 100
		decimal[] prices = [100m, 110m, 90m, 105m, 95m, 200m];

		for (int i = 0; i < prices.Length; i++)
		{
			var result = builder.Process(subscription, new MockTransform
			{
				Price = prices[i],
				Volume = 10m,
				Time = time.AddSeconds(i)
			});

			candles.AddRange(result);
		}

		// Should have finished candle (finished when 6th tick arrives)
		// Note: builder.Process yields same object multiple times, so we group by OpenTime to get unique candles
		var uniqueFinished = candles
			.Where(c => c.State == CandleStates.Finished)
			.GroupBy(c => c.OpenTime)
			.Select(g => g.Last())
			.ToList();

		uniqueFinished.Count.AssertEqual(1);

		var candle = uniqueFinished[0] as MedianPriceCandleMessage;
		IsNotNull(candle);
		candle.TotalTicks.AssertEqual(5);
		candle.MedianPrice.AssertEqual(100m);
		candle.Prices.Count.AssertEqual(5);
	}

	[TestMethod]
	public void CustomCandleBuilder_UnregisterWorks()
	{
		var exchangeProvider = new MockExchangeInfoProvider();
		var provider = new CandleBuilderProvider(exchangeProvider);

		var customBuilder = new MedianPriceCandleBuilder(exchangeProvider);
		provider.Register(customBuilder);
		provider.IsRegistered(typeof(MedianPriceCandleMessage)).AssertTrue();

		provider.UnRegister(customBuilder);
		provider.IsRegistered(typeof(MedianPriceCandleMessage)).AssertFalse();
	}

	[TestMethod]
	public void CustomCandleBuilder_MultipleCandles()
	{
		var builder = new MedianPriceCandleBuilder(new MockExchangeInfoProvider());

		var subscription = new MockCandleBuilderSubscription
		{
			Message = new MarketDataMessage
			{
				SecurityId = CreateSecurityId(),
				DataType2 = DataType.Create<MedianPriceCandleMessage>(3), // Close after 3 ticks
			}
		};

		var candles = new List<CandleMessage>();
		var time = new DateTime(2024, 1, 1, 10, 0, 0).UtcKind();

		// Send 7 ticks -> should produce 2 finished candles + 1 active
		for (int i = 0; i < 7; i++)
		{
			var result = builder.Process(subscription, new MockTransform
			{
				Price = 100m + i,
				Volume = 10m,
				Time = time.AddSeconds(i)
			});

			candles.AddRange(result);
		}

		// Note: builder.Process yields same object multiple times, so we group by OpenTime to get unique candles
		var uniqueFinished = candles
			.Where(c => c.State == CandleStates.Finished)
			.GroupBy(c => c.OpenTime)
			.Select(g => g.Last())
			.OrderBy(c => c.OpenTime)
			.ToList();

		uniqueFinished.Count.AssertEqual(2);

		// First candle: prices 100, 101, 102 -> median = 101
		var first = uniqueFinished[0] as MedianPriceCandleMessage;
		IsNotNull(first);
		first.MedianPrice.AssertEqual(101m);

		// Second candle: prices 103, 104, 105 -> median = 104
		var second = uniqueFinished[1] as MedianPriceCandleMessage;
		IsNotNull(second);
		second.MedianPrice.AssertEqual(104m);

		// Active candle has 1 tick (106)
		var active = subscription.CurrentCandle as MedianPriceCandleMessage;
		IsNotNull(active);
		active.TotalTicks.AssertEqual(1);
		active.Prices.Count.AssertEqual(1);
	}

	#endregion
}
