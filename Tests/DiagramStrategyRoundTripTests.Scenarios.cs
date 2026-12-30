namespace StockSharp.Tests;

using StockSharp.Diagram;
using StockSharp.Diagram.Elements;

using static StockSharp.Messages.Sides;

public partial class DiagramStrategyRoundTripTests
{
	private static readonly DateTime _session = new(2025, 4, 1, 10, 0, 0, DateTimeKind.Utc);

	#region Candle strategies

	/// <summary>Enter on strong upward trends and close on a reversal or the session cutoff.</summary>
	/// <param name="immediate">Deliver each five-minute bar on its last minute instead of the next one.</param>
	[TestMethod]
	[DataRow(true)]
	[DataRow(false)]
	public Task ReplayTrendWithAdxFilter(bool immediate)
		=> CheckStockDiagramAsync("Trend", immediate,
		[
			(8, 55, Buy, 324.87m), (9, 0, Sell, 324.78m), (9, 25, Buy, 327.17m), (10, 15, Sell, 325.78m),
			(10, 40, Buy, 327.09m), (10, 55, Sell, 326.19m), (14, 40, Buy, 324.18m), (16, 30, Sell, 325.33m),
			(16, 35, Buy, 325.21m), (16, 45, Sell, 325.36m), (16, 50, Buy, 325.89m), (17, 50, Sell, 325.98m),
			(17, 55, Buy, 326.12m), (18, 0, Sell, 325.78m),
		],
		[
			(8, 56, Buy, 324.60m), (9, 1, Sell, 324.44m), (9, 26, Buy, 327.30m), (10, 16, Sell, 325.58m),
			(10, 41, Buy, 326.88m), (10, 56, Sell, 326.30m), (14, 41, Buy, 323.85m), (16, 31, Sell, 325.36m),
			(16, 36, Buy, 325.27m), (16, 46, Sell, 325.48m), (16, 51, Buy, 325.94m), (17, 51, Sell, 325.99m),
			(17, 56, Buy, 326.01m), (18, 1, Sell, 325.65m),
		]);

	/// <summary>Buy below the lower band with low RSI and close above the moving average.</summary>
	/// <param name="immediate">Deliver each five-minute bar on its last minute instead of the next one.</param>
	[TestMethod]
	[DataRow(true)]
	[DataRow(false)]
	public Task ReplayBollingerBandsWithRsiFilter(bool immediate)
		=> CheckStockDiagramAsync("BollingerBands", immediate,
		[
			(11, 45, Buy, 324.80m), (13, 50, Sell, 323.14m), (14, 5, Buy, 320.82m), (14, 40, Sell, 324.16m),
		],
		[
			(11, 46, Buy, 324.62m), (13, 51, Sell, 322.74m), (14, 6, Buy, 321.01m), (14, 41, Sell, 323.83m),
		]);

	/// <summary>Compute the breakout levels without including the current candle.</summary>
	/// <param name="immediate">Deliver each five-minute bar on its last minute instead of the next one.</param>
	[TestMethod]
	[DataRow(true)]
	[DataRow(false)]
	public Task ReplayBreakoutOfPreviousCandleChannel(bool immediate)
		=> CheckStockDiagramAsync("Channel", immediate,
		[
			(9, 25, Buy, 327.17m), (10, 15, Sell, 325.78m), (14, 40, Buy, 324.18m),
			(16, 30, Sell, 325.33m), (17, 30, Buy, 326.34m), (18, 0, Sell, 325.78m),
		],
		[
			(9, 26, Buy, 327.30m), (10, 16, Sell, 325.58m), (14, 41, Buy, 323.85m),
			(16, 31, Sell, 325.36m), (17, 31, Buy, 326.43m), (18, 1, Sell, 325.65m),
		]);

	/// <summary>Place a sell only on a buy fill and cancel the unmatched buy at the cutoff.</summary>
	/// <param name="immediate">Deliver each five-minute bar on its last minute instead of the next one.</param>
	[TestMethod]
	[DataRow(true)]
	[DataRow(false)]
	public async Task ReplayGridWithMatchedExitsAndMassCancellation(bool immediate)
	{
		// The 07:10 minute trades below 326. Only the grid placed at 07:10 catches that crossing.
		var orders = await CheckStockDiagramAsync("Grid", immediate,
		[
			(7, 11, Buy, 326), (7, 13, Sell, 327), (7, 35, Buy, 325),
			(7, 54, Buy, 324), (8, 24, Sell, 325), (8, 32, Sell, 326),
		],
		[
			(7, 32, Buy, 326), (7, 35, Buy, 325), (7, 54, Buy, 324),
			(8, 24, Sell, 325), (8, 32, Sell, 326), (9, 25, Sell, 327),
		]);

		AreEqual(7, orders.Length);
		var cancelled = orders.Single(o => o.Balance > 0);
		AreEqual(Buy, cancelled.Side);
		AreEqual(300m, cancelled.Price);
		AreEqual(1m, cancelled.Balance);
		AreEqual(new DateTime(2021, 12, 2, 16, immediate ? 5 : 6, 0, DateTimeKind.Utc), cancelled.CancelledTime);
	}

	// Market fills use the last minute of the five-minute bar or the following minute in delayed mode.
	// The SBER minute close is the ask, with the bid two ticks below it. All times are UTC.
	private async Task<Order[]> CheckStockDiagramAsync(string name, bool immediate,
		(int Hour, int Minute, Sides Side, decimal Price)[] onClose,
		(int Hour, int Minute, Sides Side, decimal Price)[] onNextMinute)
	{
		var date = new DateTime(2021, 12, 2, 0, 0, 0, DateTimeKind.Utc);
		var stock = Stock("SBER@MICEX");
		var (trades, orders) = await ReplayDiagramAsync(name, Helper.GetResourceStorage(), date, date.AddDays(1), [stock], immediate);

		var expected = immediate ? onClose : onNextMinute;
		AreEqual(expected.Length, trades.Length,
			string.Join(", ", trades.Select(t => $"{t.Trade.ServerTime:HH:mm:ss} {t.Order.Side} {t.Trade.Volume}@{t.Trade.Price}")));
		for (var i = 0; i < trades.Length; i++)
		{
			var (hour, minute, side, price) = expected[i];
			CheckFill(trades[i], stock.Id, side, 1, price, date.AddHours(hour).AddMinutes(minute));
		}

		return orders;
	}

	#endregion

	#region Spread

	/// <summary>Open a one-to-two spread only on matching quote intervals and close both legs on convergence.</summary>
	/// <param name="delayed">Move the second Gazprom quote outside the one-second synchronization interval.</param>
	[TestMethod]
	[DoNotParallelize]
	[DataRow(false)]
	[DataRow(true)]
	public async Task ReplaySpreadSkipsQuotesFromDifferentIntervals(bool delayed)
	{
		var sber = Stock("SBER@MICEX");
		var gazp = Stock("GAZP@TQBR");
		var storage = await SpreadHistoryAsync(sber, gazp, delayed);
		var (trades, orders) = await ReplayDiagramAsync("Spread", storage, _session.Date, _session.AddMinutes(2), [sber, gazp], immediate: true);
		AreEqual(4, orders.Length);
		AreEqual(4, trades.Length);

		var entryTime = _session.AddSeconds(delayed ? 69 : 23);
		var exitTime = entryTime.AddSeconds(23);
		var sberFills = trades.Where(t => t.Order.Security.Id == sber.Id).ToArray();
		var gazpFills = trades.Where(t => t.Order.Security.Id == gazp.Id).ToArray();
		AreEqual(2, sberFills.Length);
		AreEqual(2, gazpFills.Length);
		CheckFill(sberFills[0], sber.Id, Sell, 1, delayed ? 305.31m : 305.22m, entryTime);
		CheckFill(gazpFills[0], gazp.Id, Buy, 2, delayed ? 128.55m : 128.53m, entryTime);
		CheckFill(sberFills[1], sber.Id, Buy, 1, delayed ? 305.31m : 305.27m, exitTime);
		CheckFill(gazpFills[1], gazp.Id, Sell, 2, 128.55m, exitTime);
	}

	private async Task<IStorageRegistry> SpreadHistoryAsync(Security sber, Security gazp, bool delayed)
	{
		var files = new MemoryFileSystem();
		var storage = files.GetStorage(files.GetSubTemp());

		async Task SaveQuotes(Security security, params (int Seconds, decimal Bid, decimal BidSize, decimal Ask, decimal AskSize)[] quotes)
		{
			var id = security.ToSecurityId();
			await storage.GetLevel1MessageStorage(id).SaveAsync([.. quotes.Select(q => new Level1ChangeMessage
			{
				SecurityId = id,
				ServerTime = _session.AddSeconds(q.Seconds),
				Changes =
				{
					[Level1Fields.BestBidPrice] = q.Bid,
					[Level1Fields.BestBidVolume] = q.BidSize,
					[Level1Fields.BestAskPrice] = q.Ask,
					[Level1Fields.BestAskVolume] = q.AskSize,
				},
			})], CancellationToken);
		}

		// First five best quotes from the SBER/GAZP exercise. Delay only the second GAZP update.
		await SaveQuotes(sber,
			(0, 305.19m, 7324, 305.23m, 2323), (23, 305.22m, 2514, 305.26m, 6948),
			(46, 305.25m, 3200, 305.27m, 1756), (69, 305.31m, 3634, 305.33m, 7289), (92, 305.27m, 7839, 305.31m, 5498));
		await SaveQuotes(gazp,
			(0, 128.53m, 7419, 128.55m, 284), (delayed ? 26 : 23, 128.47m, 7347, 128.53m, 183),
			(46, 128.55m, 73, 128.57m, 2226), (69, 128.53m, 5032, 128.55m, 2822), (92, 128.55m, 4059, 128.59m, 5632));

		return storage;
	}

	#endregion

	#region Straddle

	private const string _callId = "RI110000BF5@FORTS";
	private const string _putId = "RI110000BR5@FORTS";

	/// <summary>Two separate book messages with the same timestamp do not directly trigger AND.</summary>
	[TestMethod]
	[DoNotParallelize]
	public async Task ReplayStraddleWithoutSyncDoesNotEnter()
	{
		var (trades, orders) = await ReplayStraddleAsync(BypassBookSync);
		AreEqual(0, orders.Length);
		AreEqual(0, trades.Length);
	}

	/// <summary>Both legs open on synchronized books and close when the basket delta crosses the threshold.</summary>
	[TestMethod]
	[DoNotParallelize]
	public async Task ReplayStraddleClosesBothLegsOnDelta()
	{
		var (trades, orders) = await ReplayStraddleAsync();
		AreEqual(4, orders.Length);
		AreEqual(4, trades.Length);
		CheckOptionFills(trades, OptionTypes.Call, _session.AddMinutes(5));
		CheckOptionFills(trades, OptionTypes.Put, _session.AddMinutes(5));
	}

	/// <summary>Unwind a single fill immediately, before the next change in delta.</summary>
	/// <param name="cancelled">The option whose passive IOC order expires.</param>
	[TestMethod]
	[DoNotParallelize]
	[DataRow(OptionTypes.Call)]
	[DataRow(OptionTypes.Put)]
	public async Task ReplayStraddleUnwindsOnlyTheFilledLeg(OptionTypes cancelled)
	{
		var (trades, orders) = await ReplayStraddleAsync(model => UsePassiveIoc(model, cancelled));
		AreEqual(3, orders.Length);
		AreEqual(2, trades.Length);
		CheckCancelledLeg(orders, cancelled);
		CheckOptionFills(trades, cancelled == OptionTypes.Call ? OptionTypes.Put : OptionTypes.Call, _session);
	}

	/// <summary>When both orders expire, no compensating order should open a position.</summary>
	[TestMethod]
	[DoNotParallelize]
	public async Task ReplayStraddleBothOrdersExpireWithoutFills()
	{
		var (trades, orders) = await ReplayStraddleAsync(model =>
		{
			UsePassiveIoc(model, OptionTypes.Call);
			UsePassiveIoc(model, OptionTypes.Put);
		});

		AreEqual(2, orders.Length);
		AreEqual(0, trades.Length);
		CheckCancelledLeg(orders, OptionTypes.Call);
		CheckCancelledLeg(orders, OptionTypes.Put);
	}

	private void CheckOptionFills(MyTrade[] trades, OptionTypes leg, DateTime exitTime)
	{
		var (id, ask, bid) = leg == OptionTypes.Call ? (_callId, 5870m, 5520m) : (_putId, 5930m, 5540m);
		var fills = trades.Where(t => t.Order.Security.Id == id).ToArray();
		AreEqual(2, fills.Length, id);
		CheckFill(fills[0], id, Buy, 1, ask, _session);
		CheckFill(fills[1], id, Sell, 1, bid, exitTime);
	}

	private void CheckCancelledLeg(Order[] orders, OptionTypes leg)
	{
		var id = leg == OptionTypes.Call ? _callId : _putId;
		var order = orders.Single(o => o.Security.Id == id);
		AreEqual(Buy, order.Side);
		AreEqual(10m, order.Price);
		AreEqual(1m, order.Balance);
		AreEqual(_session, order.CancelledTime);
	}

	// Keep the same strategy for the negative control. Only the two book signals bypass Sync.
	private static void BypassBookSync(ICompositionModel model)
	{
		var graph = (InMemoryCompositionModelBehavior)model.Behavior;
		var sync = graph.FindNodeByKey("BookSync");
		foreach (var link in graph.GetLinksForNode(sync).ToArray())
			graph.RemoveLink(link);
		graph.RemoveNode(sync);

		var gate = graph.FindNodeByKey("BothBooks");
		foreach (var key in new[] { "CallReady", "PutReady" })
		{
			var input = gate.Element.InputSockets.First(s => !s.IsConnected);
			graph.AddLink(graph.FindNodeByKey(key), SocketId(StaticSocketIds.Output), gate, input.Id);
		}
	}

	private static void UsePassiveIoc(ICompositionModel model, OptionTypes leg)
	{
		// Zero selects a market order. A ten-point IOC is below either ask and expires unfilled.
		((VariableDiagramElement)model.FindElementByKey(leg + "Price")).Value = (Unit)10m;
		((OrderRegisterDiagramElement)model.FindElementByKey("Buy" + leg)).TimeInForce = TimeInForce.CancelBalance;
	}

	private async Task<(MyTrade[] Trades, Order[] Orders)> ReplayStraddleAsync(Action<ICompositionModel> configure = null)
	{
		var expiry = new DateTime(2025, 6, 19, 15, 50, 0, DateTimeKind.Utc);
		var future = new Security
		{
			Id = "RIM5@FORTS", Type = SecurityTypes.Future, ExpiryDate = expiry,
			PriceStep = 10, VolumeStep = 1, Decimals = 0,
		};

		Security Option(string id, OptionTypes type) => new()
		{
			Id = id, Type = SecurityTypes.Option, OptionType = type, Strike = 110000, ExpiryDate = expiry,
			UnderlyingSecurityId = future.Id, PriceStep = 10, VolumeStep = 1, Decimals = 0,
		};

		var call = Option(_callId, OptionTypes.Call);
		var put = Option(_putId, OptionTypes.Put);

		// Best levels reconstructed from the option exercise's Level1 data. The two books have
		// identical timestamps but reach the diagram as distinct messages.
		var files = new MemoryFileSystem();
		var storage = files.GetStorage(files.GetSubTemp());
		await storage.GetQuoteMessageStorage(call.ToSecurityId()).SaveAsync([Book(call, 5520, 5870, _session)], CancellationToken);
		await storage.GetQuoteMessageStorage(put.ToSecurityId()).SaveAsync([Book(put, 5540, 5930, _session)], CancellationToken);

		Level1ChangeMessage FuturePrice(DateTime time, decimal last) => new()
		{
			SecurityId = future.ToSecurityId(),
			ServerTime = time,
			Changes = { [Level1Fields.LastTradePrice] = last },
		};

		var change = _session.AddMinutes(5);
		await storage.GetLevel1MessageStorage(future.ToSecurityId()).SaveAsync(
			[FuturePrice(_session, 109960), FuturePrice(change, 110010)], CancellationToken);

		return await ReplayDiagramAsync("Straddle", storage, _session.Date, change.AddMinutes(1), [future, call, put], immediate: true, configure);
	}

	#endregion

	#region Replay

	private static Security Stock(string id)
		=> new() { Id = id, Type = SecurityTypes.Stock, PriceStep = 0.01m, VolumeStep = 1, Decimals = 2 };

	private async Task<CompositionDiagramElement> LoadScenarioAsync(string name, Security[] securities, Action<ICompositionModel> configure)
	{
		var path = Path.Combine(Helper.ResFolder, "Diagrams", name + ".json");
		var data = await File.ReadAllBytesAsync(path, CancellationToken);
		var registry = new CompositionRegistry<InMemoryCompositionModelNode, InMemoryCompositionModelLink>(
			() => new InMemoryCompositionModelBehavior());
		registry.FillDefault();

		// Security variables persist identifiers. Multi-instrument tests temporarily register
		// the exercise's contracts so both loads resolve the price steps and option metadata.
		var provider = (CollectionSecurityProvider)ServicesRegistry.SecurityProvider;
		var added = new List<Security>();
		if (securities.Length > 1)
		{
			foreach (var security in securities)
			{
				if (await provider.LookupByIdAsync(security.ToSecurityId(), CancellationToken) is null)
					added.Add(security);
			}
		}

		try
		{
			provider.AddRange(added);
			using var original = await Restore(registry, await data.DeserializeInvariantAsync(CancellationToken));
			IsFalse(original.HasErrors, name);
			configure?.Invoke(original.Model);

			var saved = await SaveThroughText(registry, original, includeCoordinates: false);
			var restored = await Restore(registry, saved);
			IsFalse(restored.HasErrors, name);
			AreEqual(original.Elements.Count(), restored.Elements.Count(), name);
			return restored;
		}
		finally
		{
			provider.RemoveRange(added);
		}
	}

	private async Task<(MyTrade[] Trades, Order[] Orders)> ReplayDiagramAsync(string name, IStorageRegistry storage,
		DateTime start, DateTime stop, Security[] securities, bool immediate, Action<ICompositionModel> configure = null)
	{
		var restored = await LoadScenarioAsync(name, securities, configure);
		var portfolio = Portfolio.CreateSimulator();
		using var connector = BacktestingTests.CreateDeterministicConnector(new CollectionSecurityProvider(securities),
			new CollectionPortfolioProvider([portfolio]), storage, start, stop);

		if (!immediate)
			connector.Adapter.SendFinishedCandlesImmediatelly = false;

		connector.EmulationAdapter.Settings.MatchOnTouch = false;
		((MarketEmulator)connector.EmulationAdapter.Emulator).RandomProvider = new DefaultEmulationRandomizer(42);

		using var strategy = new DiagramStrategy
		{
			Composition = restored,
			Security = securities[0],
			Portfolio = portfolio,
			Connector = connector,
			Volume = 1,
			WaitRulesOnStop = false,
		};

		var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		strategy.Error += (_, error) => done.TrySetException(error);
		connector.Error += error => done.TrySetException(error);
		connector.StateChanged2 += state =>
		{
			if (state == ChannelStates.Stopped)
				done.TrySetResult();
		};

		strategy.Reset();
		await strategy.StartAsync(CancellationToken);
		connector.Connect();
		await connector.StartAsync(CancellationToken);
		await done.Task.WaitAsync(TimeSpan.FromSeconds(45), CancellationToken);

		var orders = strategy.Orders.ToArray();
		var trades = strategy.MyTrades.OrderBy(t => t.Trade.ServerTime).ThenBy(t => t.Trade.Id).ToArray();
		foreach (var order in orders)
			AreEqual(OrderStates.Done, order.State, order.ToString());

		foreach (var security in securities)
		{
			var position = strategy.GetPositionValue(security, portfolio);
			if (trades.Any(t => t.Order.Security.Id == security.Id))
				IsTrue(position.HasValue, security.Id);

			AreEqual(0m, position.GetValueOrDefault(), security.Id);
		}

		return (trades, orders);
	}

	private void CheckFill(MyTrade trade, string securityId, Sides side, decimal volume, decimal price, DateTime time)
	{
		AreEqual(securityId, trade.Order.Security.Id);
		AreEqual(side, trade.Order.Side, securityId);
		AreEqual(volume, trade.Trade.Volume, securityId);
		AreEqual(price, trade.Trade.Price, securityId);
		AreEqual(time, trade.Trade.ServerTime, securityId);
	}

	#endregion
}
