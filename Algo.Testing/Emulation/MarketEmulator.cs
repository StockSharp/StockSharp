namespace StockSharp.Algo.Testing.Emulation;

using StockSharp.Algo.Commissions;
using StockSharp.Localization;
using StockSharp.MatchingEngine;

using OrderQueue = Ecng.Collections.PriorityQueue<long, StockSharp.Messages.Message>;

/// <summary>
/// Market emulator v2 with modular architecture.
/// Wraps <see cref="MatchingEngineAdapter"/> and adds emulation-specific logic
/// (random volumes, tick/L1→orderbook conversion, candle matching, commissions, price limits).
/// </summary>
public class MarketEmulator : BaseLogReceiver, IMarketEmulator
{
	private readonly SemaphoreSlim _stateGate = new(1, 1);
	private int _resetVersion;
	private readonly Dictionary<SecurityId, SecurityEmulator> _securityEmulators = [];
	private readonly MatchingEngineAdapter _engine = new();
	private readonly ICommissionManager _commissionManager = new CommissionManager();
	private DateTime _currentTime;
	private DateTime _lastInputTime;
	private readonly OrderQueue _pendingOrders = new(static (x, y) => Math.Abs(x - y));

	private IEmulationRandomizer _randomProvider = new DefaultEmulationRandomizer();

	// Historical bars need a price path. A live adapter already supplies that path, including revisions.
	internal bool ReplayHistoricalCandles { get; init; } = true;

	/// <summary>
	/// Initializes a new instance.
	/// </summary>
	public MarketEmulator(
		ISecurityProvider securityProvider,
		IPortfolioProvider portfolioProvider,
		IExchangeInfoProvider exchangeInfoProvider,
		IdGenerator transactionIdGenerator)
	{
		SecurityProvider = securityProvider ?? throw new ArgumentNullException(nameof(securityProvider));
		PortfolioProvider = portfolioProvider ?? throw new ArgumentNullException(nameof(portfolioProvider));
		ExchangeInfoProvider = exchangeInfoProvider ?? throw new ArgumentNullException(nameof(exchangeInfoProvider));
		TransactionIdGenerator = transactionIdGenerator ?? throw new ArgumentNullException(nameof(transactionIdGenerator));

		_engine.TransactionIdGenerator = transactionIdGenerator;

		// The emulated account is the portfolio it stands for and starts with that portfolio's money.
		_engine.PortfolioManager.InitialMoney = name => PortfolioProvider.LookupByPortfolioName(name) is { } portfolio
			? portfolio.CurrentValue ?? portfolio.BeginValue
			: null;
	}

	/// <inheritdoc />
	public ISecurityProvider SecurityProvider { get; }

	/// <inheritdoc />
	public IPortfolioProvider PortfolioProvider { get; }

	/// <inheritdoc />
	public IExchangeInfoProvider ExchangeInfoProvider { get; }

	/// <summary>
	/// Transaction id generator.
	/// </summary>
	public IdGenerator TransactionIdGenerator { get; }

	/// <inheritdoc />
	public MarketEmulatorSettings Settings { get; } = new();

	/// <inheritdoc />
	public IEmulationRandomizer RandomProvider
	{
		get => _randomProvider;
		set => _randomProvider = value ?? throw new ArgumentNullException(nameof(value));
	}

	/// <summary>
	/// Order ID generator.
	/// </summary>
	public IncrementalIdGenerator OrderIdGenerator
	{
		get => _engine.OrderIdGenerator;
		set => _engine.OrderIdGenerator = value;
	}

	/// <summary>
	/// Trade ID generator.
	/// </summary>
	public IncrementalIdGenerator TradeIdGenerator
	{
		get => _engine.TradeIdGenerator;
		set => _engine.TradeIdGenerator = value;
	}

	/// <summary>
	/// Processed message count.
	/// </summary>
	public long ProcessedMessageCount { get; private set; }

	/// <inheritdoc />
	public override DateTime CurrentTime => _currentTime;

	/// <inheritdoc />
	public event Func<Message, CancellationToken, ValueTask> NewOutMessageAsync;

	/// <summary>
	/// Extended verification mode.
	/// </summary>
	public bool VerifyMode { get; set; }

	/// <summary>
	/// Portfolio manager for handling portfolio state.
	/// </summary>
	public EmulatedPortfolioManager PortfolioManager => _engine.PortfolioManager;

	/// <summary>
	/// State the emulation keeps for one security: its book, its orders and its definition.
	/// </summary>
	/// <param name="securityId">Security to read.</param>
	/// <returns>The state.</returns>
	public SecurityState GetSecurityState(SecurityId securityId) => _engine.GetSecurityState(securityId);

	private async ValueTask<SecurityEmulator> GetEmulatorAsync(SecurityId securityId, CancellationToken cancellationToken)
	{
		securityId.GetHashCode(); // force caching

		if (!_securityEmulators.TryGetValue(securityId, out var emulator))
		{
			emulator = new SecurityEmulator(this, _engine, securityId);
			_securityEmulators[securityId] = emulator;

			var sec = await SecurityProvider.LookupByIdAsync(securityId, cancellationToken);
			if (sec != null)
			{
				var secMsg = sec.ToMessage();
				_engine.GetSecurityState(securityId).ProcessSecurity(secMsg);
			}
		}

		return emulator;
	}

	/// <inheritdoc />
	async ValueTask IMessageTransport.SendInMessageAsync(Message message, CancellationToken cancellationToken)
	{
		MatchingEngineAdapter.ValidateTradePrices(message);

		await _stateGate.WaitAsync(cancellationToken);
		try
		{
			await ProcessInputAsync(message, cancellationToken);
		}
		finally
		{
			_stateGate.Release();
		}
	}

	private async ValueTask ProcessInputAsync(Message message, CancellationToken cancellationToken)
	{
		// Only a reading of the market is held to the data clock. Everything else reaches the emulator
		// carrying a time that is behind it by construction: the stop signal carries the moment the run
		// was told to stop at, and an order or a subscription carries the connector's clock, which only
		// follows what the emulator has handed back. A bar held until its close moves the emulator's
		// clock and not the connector's, so anything sent in that window is stamped behind. Judging
		// such a message as data ends an ordinary run with an exception.
		var isData = message.Type is not (MessageTypes.Reset or MessageTypes.EmulationState)
			&& message is not (BaseConnectionMessage or OrderMessage or ISubscriptionMessage);
		var hasTime = message.LocalTime != default;

		if (isData && hasTime)
		{
			if (_lastInputTime != default && message.LocalTime < _lastInputTime)
				throw new InvalidOperationException($"Message {message.Type} time {message.LocalTime:O} is less than current emulator time {_lastInputTime:O}");

			_lastInputTime = message.LocalTime;
		}

		var results = new List<Message>();

		try
		{
			SyncEngineSettings();

			// A reset discards pending events instead of advancing the old run to the reset time.
			if (message.Type != MessageTypes.Reset && !await AdvanceTimeAsync(message.LocalTime, cancellationToken))
				return;

			await ProcessMessageAsync(message, results, cancellationToken);

			// Once per batch: the manager accumulates, so a trade swept twice is charged twice.
			await ApplyCommissionsAsync(results, cancellationToken);
		}
		catch (Exception ex)
		{
			results.Add(ex.ToErrorMessage());
		}

		if (message.Type != MessageTypes.Reset)
			ProcessedMessageCount++;

		await PublishResultsAsync(results, cancellationToken);
	}

	private async ValueTask<bool> PublishResultsAsync(List<Message> results, CancellationToken cancellationToken)
	{
		var version = _resetVersion;
		var allowStore = Settings.AllowStoreGenerateMessages;
		// The accounts as the batch left them; most batches report on none and need no record of them.
		var accounts = results.Exists(static m => m is PositionChangeMessage)
			? _engine.PortfolioManager.GetAllPortfolios().ToDictionary(account => account, account => account.Version)
			: null;

		foreach (var msg in results)
		{
			// An order a subscriber sends in reaction to a message runs before the rest of the batch is delivered and
			// reports the account it leaves, so what the batch still holds about that account is older.
			if (accounts is not null && msg is PositionChangeMessage report && IsOutdated(report, accounts))
				continue;

			if (!allowStore)
				msg.OfflineMode = MessageOfflineModes.Ignore;

			// Forward only: a transaction and a state of a bar in flight are both stamped with the
			// moment they belong to, which is behind the feed, and the clock must not follow them back.
			if (msg.LocalTime > _currentTime)
				_currentTime = msg.LocalTime;

			// A subscriber can submit and await an order before the next result is published.
			_stateGate.Release();
			try
			{
				await SendOutMessageAsync(msg, cancellationToken);
			}
			finally
			{
				// Restore ownership even when the callback cancelled the run.
				await _stateGate.WaitAsync(CancellationToken.None);
			}

			// A reset while the gate was open invalidates both the remaining reports and the input in flight.
			if (version != _resetVersion)
				return false;
		}

		return true;
	}

	private void SyncEngineSettings()
	{
		_engine.Settings.CheckMoney = Settings.CheckMoney;
		_engine.Settings.CheckTradingState = Settings.CheckTradingState;
		_engine.Settings.IncreaseDepthVolume = Settings.IncreaseDepthVolume;
		_engine.Settings.InitialOrderId = Settings.InitialOrderId;
		_engine.Settings.InitialTradeId = Settings.InitialTradeId;
	}

	private async ValueTask ProcessMessageAsync(Message message, List<Message> results, CancellationToken cancellationToken)
	{
		if (message.Type == MessageTypes.Reset)
		{
			Reset();
			results.Add(new ResetMessage());
			return;
		}

		if (message is EmulationStateMessage { State: ChannelStates.Stopping })
		{
			_pendingOrders.Clear();
			return;
		}

		if (message.Type == MessageTypes.Time)
		{
			ProcessTime(message.LocalTime, results);

			if (message.LocalTime > _currentTime && !results.Exists(m => m.LocalTime >= message.LocalTime))
				results.Add(new TimeMessage { LocalTime = message.LocalTime, ServerTime = message.LocalTime });

			return;
		}

		// A bar that closed by now reaches the book before this message acts on it. Forward only:
		// an order is stamped with the bar it reacted to, which is behind where the run has got to.
		if (message.LocalTime >= _currentTime)
			ProcessTime(message.LocalTime, results);

		switch (message.Type)
		{
			case MessageTypes.EmulationState:
				// Every state other than the stop signal handled above arrives here on purpose, and
				// there is nothing to do with it: the emulator keeps no run state of its own.
				break;

			case MessageTypes.QuoteChange:
			{
				var quoteMsg = (QuoteChangeMessage)message;
				(await GetEmulatorAsync(quoteMsg.SecurityId, cancellationToken)).OnQuoteChange();

				var state = _engine.GetSecurityState(quoteMsg.SecurityId);

				if (state.TryApplyQuoteChange(quoteMsg))
				{
					// A depth-only replay has no tick to sweep a resting order. Publish the book
					// once, after removing any balance crossed by the new market.
					if (state.OrderManager.Count > 0)
						CheckLimitOrders(state, state.OrderBook.BestBid?.price, state.OrderBook.BestAsk?.price, quoteMsg.LocalTime, results);

					if (state.HasDepthSubscription)
						results.Add(state.OrderBook.ToMessage(quoteMsg.LocalTime, quoteMsg.ServerTime));
				}
				break;
			}

			case MessageTypes.Level1Change:
			{
				var l1Msg = (Level1ChangeMessage)message;
				var emulator = await GetEmulatorAsync(l1Msg.SecurityId, cancellationToken);
				var (bid, ask) = emulator.ProcessLevel1(l1Msg);

				// A print can reach a resting limit even when the new quote has moved back.
				if (l1Msg.TryGetDecimal(Level1Fields.LastTradePrice) is decimal last && last > 0)
				{
					bid = Math.Max(bid ?? last, last);
					ask = Math.Min(ask ?? last, last);
				}

				MatchAndPublishDepth(l1Msg.SecurityId, bid, ask, l1Msg.LocalTime, l1Msg.ServerTime, results);

				// The engine owns the trading state and stop triggers for every feed.
				_engine.ProcessMessage(l1Msg, results);
				break;
			}

			case MessageTypes.Execution:
				await ProcessExecutionAsync((ExecutionMessage)message, results, cancellationToken);
				break;

			case MessageTypes.OrderRegister:
			case MessageTypes.OrderCancel:
			case MessageTypes.OrderReplace:
			case MessageTypes.OrderGroupCancel:
				SubmitOrderRequest(message, results);
				break;

			case MessageTypes.OrderStatus:
			{
				var engineResults = new List<Message>();
				_engine.ProcessMessage(message, engineResults);
				results.AddRange(engineResults);
				break;
			}

			case MessageTypes.PortfolioLookup:
			{
				var engineResults = new List<Message>();
				_engine.ProcessMessage(message, engineResults);
				results.AddRange(engineResults);
				break;
			}

			case MessageTypes.Security:
			{
				var secMsg = (SecurityMessage)message;
				await GetEmulatorAsync(secMsg.SecurityId, cancellationToken);
				_engine.GetSecurityState(secMsg.SecurityId).ProcessSecurity(secMsg);
				break;
			}

			case MessageTypes.PositionChange:
			{
				var engineResults = new List<Message>();
				_engine.ProcessMessage(message, engineResults);
				results.AddRange(engineResults);
				break;
			}

			case MessageTypes.MarketData:
			{
				var mdMsg = (MarketDataMessage)message;
				if (!mdMsg.SecurityId.IsAllSecurity())
				{
					(await GetEmulatorAsync(mdMsg.SecurityId, cancellationToken)).ProcessMarketData(mdMsg);
					_engine.GetSecurityState(mdMsg.SecurityId).ProcessMarketData(mdMsg);
				}
				break;
			}

			case HistoryMessageTypes.CommissionRule:
				// A rule accumulates what it has charged for, so the emulator counts on a copy of its own.
				_commissionManager.Rules.Add(await ((CommissionRuleMessage)message).Rule.CloneAsync(cancellationToken));
				break;

			case HistoryMessageTypes.HistoryEnd:
			{
				// A security the emulator has never been shown has no market to close.
				if (_securityEmulators.TryGetValue(((HistoryEndMessage)message).SecurityId, out var ended))
					ended.EndHistory(message.LocalTime);

				break;
			}

			default:
				if (message is CandleMessage candleMsg)
				{
					var emulator = await GetEmulatorAsync(candleMsg.SecurityId, cancellationToken);
					if (ReplayHistoricalCandles)
						emulator.ProcessCandle(candleMsg, results);
					else
					{
						// Replaying a running bar would reset the close to the open on every update.
						// With only candles available, match at the latest price, never at earlier extremes.
						if (!emulator.HasPriceFeed && candleMsg.ClosePrice > 0)
							ReplayCandle(candleMsg.SecurityId, emulator, candleMsg, candleMsg.LocalTime, results);

						results.Add(candleMsg);
					}
				}
				break;
		}

		// Process time-based events
		ProcessTime(message.LocalTime, results);
	}

	private bool IsOutdated(PositionChangeMessage report, Dictionary<EmulatedPortfolio, long> accounts)
		=> !report.PortfolioName.IsEmpty()
			&& _engine.PortfolioManager.TryGetPortfolio(report.PortfolioName, out var account)
			&& accounts.TryGetValue(account, out var version)
			&& account.Version != version;

	/// <summary>
	/// Match a historical bar along its price path or a live update at its latest price.
	/// </summary>
	/// <remarks>
	/// Each print moves the book and sweeps the resting orders as a real one does. They are not
	/// published: whoever asked for candles gets candles.
	/// </remarks>
	private void ReplayCandle(SecurityId securityId, SecurityEmulator emulator, CandleMessage candle, DateTime time, List<Message> results)
	{
		// Without recorded extreme times, a bar that closed up is walked low-first and one that
		// closed down high-first - the path that reaches both without retracing twice.
		var highFirst = candle.HighTime != default && candle.LowTime != default
			? candle.HighTime <= candle.LowTime
			: candle.ClosePrice < candle.OpenPrice;

		decimal[] prices = !ReplayHistoricalCandles
			? [candle.ClosePrice]
			: highFirst
				? [candle.OpenPrice, candle.HighPrice, candle.LowPrice, candle.ClosePrice]
				: [candle.OpenPrice, candle.LowPrice, candle.HighPrice, candle.ClosePrice];

		// The bar's own volume, spread over the prints that stand for it.
		var volume = candle.TotalVolume > 0 ? candle.TotalVolume / prices.Length : 0m;

		decimal? previous = null;

		foreach (var price in prices)
		{
			// A repeat of the last price contributes no new print.
			if (previous == price)
				continue;

			previous = price;

			var print = new ExecutionMessage
			{
				DataTypeEx = DataType.Ticks,
				SecurityId = securityId,
				LocalTime = time,
				ServerTime = time,
				TradePrice = price,
				TradeVolume = volume,
			};

			emulator.ProcessTick(print, candle, results);
			_engine.CheckStopOrders(securityId, price, time, results);
			MatchAndPublishDepth(securityId, price, price, time, time, results);
		}
	}

	private async ValueTask ProcessExecutionAsync(ExecutionMessage execMsg, List<Message> results, CancellationToken cancellationToken)
	{
		var emulator = await GetEmulatorAsync(execMsg.SecurityId, cancellationToken);

		if (execMsg.DataType == DataType.Ticks)
		{
			emulator.ProcessTick(execMsg, null, results);
			if (execMsg.TradePrice is decimal tickPrice)
			{
				_engine.CheckStopOrders(execMsg.SecurityId, tickPrice, execMsg.LocalTime, results);
				MatchAndPublishDepth(execMsg.SecurityId, tickPrice, tickPrice, execMsg.LocalTime, execMsg.ServerTime, results);
			}

			if (emulator.HasTicksSubscription)
				results.Add(execMsg);
		}
		else if (execMsg.DataType == DataType.OrderLog)
		{
			emulator.ProcessOrderLog(execMsg, results);
		}
		else if (execMsg.DataType == DataType.Transactions)
		{
			if (execMsg.HasOrderInfo())
			{
				// An order that names no side cannot be placed, and choosing one here would place an
				// order the sender never asked for.
				if (execMsg.Side is not Sides side)
					throw new ArgumentException($"Order {execMsg.TransactionId}: {nameof(execMsg.Side)} is not specified.", nameof(execMsg));

				var regMsg = new OrderRegisterMessage
				{
					TransactionId = execMsg.TransactionId,
					SecurityId = execMsg.SecurityId,
					PortfolioName = execMsg.PortfolioName,
					Side = side,
					Price = execMsg.OrderPrice,
					Volume = execMsg.OrderVolume ?? 0,
					OrderType = execMsg.OrderType ?? OrderTypes.Limit,
					TimeInForce = execMsg.TimeInForce,
					TillDate = execMsg.ExpiryDate,
					PostOnly = execMsg.PostOnly,
					LocalTime = execMsg.LocalTime,
				};
				SubmitOrderRequest(regMsg, results);
			}
		}
	}

	private void MatchAndPublishDepth(SecurityId securityId, decimal? bid, decimal? ask, DateTime localTime, DateTime serverTime, List<Message> results)
	{
		var state = _engine.GetSecurityState(securityId);

		if (state.OrderManager.Count > 0)
			CheckLimitOrders(state, bid, ask, localTime, results);

		if (state.HasDepthSubscription)
			results.Add(state.OrderBook.ToMessage(localTime, serverTime));
	}

	/// <summary>
	/// Re-evaluate resting limit orders against the current order book and execute the ones the
	/// market has moved through. Unlike stop orders, limit orders are otherwise matched only at
	/// registration time, so a tick/quote trading through a resting limit would leave it sitting
	/// in the book and later fill at a price the market has left behind.
	/// </summary>
	private void CheckLimitOrders(SecurityState state, decimal? bestBid, decimal? bestAsk, DateTime time, List<Message> results)
	{
		// The active orders are scanned without copying. Crossed ones are collected into a lazily
		// allocated list and filled after the scan, because filling removes them from the live
		// collection - the common tick crosses nothing, so no list is allocated at all.
		List<(EmulatorOrder order, decimal price)> toFill = null;

		foreach (var order in state.OrderManager.GetActiveOrders(state.SecurityId))
		{
			if (order.OrderType != OrderTypes.Limit)
				continue;

			var price = order.Side == Sides.Buy ? bestAsk : bestBid;

			if (price is null || (order.Side == Sides.Buy ? price > order.Price : price < order.Price))
				continue;

			// Only a passive order waits for a trade through its price. A newly
			// submitted marketable limit can always take displayed liquidity.
			if (!Settings.MatchOnTouch && price == order.Price)
				continue;

			// At its own price, because a resting order is the passive side and the passive side sets
			// what a trade prints at. For the market to reach past this order, everything it is standing
			// in front of has been taken first - including this. Filling it at how far the market went
			// hands a backtest a better price than the run could have had, on every resting order it
			// ever places.
			(toFill ??= []).Add((order, order.Price));
		}

		if (toFill is null)
			return;

		foreach (var (order, fillPrice) in toFill)
			FillRestingOrder(order, state, fillPrice, time, results);
	}

	private void FillRestingOrder(EmulatorOrder order, SecurityState state, decimal fillPrice, DateTime time, List<Message> results)
	{
		// Once the market reaches a resting order, only its outstanding balance can fill.
		// The triggering observation is not a second aggressive order with a volume cap.
		var volume = order.Balance;

		state.OrderBook.RemoveQuote(order.TransactionId, order.Side, order.Price);
		state.OrderManager.TryRemoveOrder(order.TransactionId, out _);

		var tradeMsg = new ExecutionMessage
		{
			DataTypeEx = DataType.Transactions,
			SecurityId = state.SecurityId,
			LocalTime = time,
			ServerTime = time,
			OriginalTransactionId = order.TransactionId,
			OrderId = order.OrderId,
			TradeId = _engine.TradeIdGenerator.GetNextId(),
			TradePrice = fillPrice,
			TradeVolume = volume,
			Side = order.Side,
			PortfolioName = order.PortfolioName,
			MarketPrice = fillPrice,
		};

		var portfolio = _engine.PortfolioManager.GetPortfolio(order.PortfolioName);
		portfolio.ProcessTrade(
			state.SecurityId, order.Side, fillPrice, volume, tradeMsg.Commission, order.MarginPrice);

		// The fill before the state it produced: a reader releasing per-order state on a final
		// state must still hold it when the trade arrives.
		results.Add(tradeMsg);

		results.Add(new ExecutionMessage
		{
			DataTypeEx = DataType.Transactions,
			LocalTime = time,
			ServerTime = time,
			SecurityId = state.SecurityId,
			OrderId = order.OrderId,
			OriginalTransactionId = order.TransactionId,
			Side = order.Side,
			Balance = 0,
			OrderVolume = order.Volume,
			OrderState = OrderStates.Done,
			PortfolioName = order.PortfolioName,
			HasOrderInfo = true,
		});

		results.Add(_engine.CreatePositionUpdate(portfolio, state.SecurityId, time, time));

		AddPortfolioUpdate(portfolio, time, results);
	}

	private void SubmitOrderRequest(Message message, List<Message> results)
	{
		var latency = Settings.Latency;

		if (latency == TimeSpan.Zero)
			ProcessOrderRequest(message, results);
		else
		{
			var order = message.Clone();
			order.LocalTime = (message.LocalTime == default ? _currentTime : message.LocalTime) + latency;
			_pendingOrders.Enqueue(order.LocalTime.Ticks, order);
		}
	}

	private void ProcessOrderRequest(Message message, List<Message> results)
	{
		// Decide once at arrival, before matching can reserve funds or consume liquidity.
		var percent = Settings.Failing;
		if (message.Type == MessageTypes.OrderRegister && percent > 0 && (percent == 100 || RandomProvider.ShouldFail(percent)))
		{
			var error = new InvalidOperationException($"{LocalizedStrings.Emulator}: {LocalizedStrings.OrderFail} ({LocalizedStrings.ErrorPercent}: {percent}%)");
			results.Add(CreateOrderResponse((OrderRegisterMessage)message, OrderStates.Failed, error: error));
			return;
		}

		_engine.ProcessMessage(message, results);
	}

	private void ProcessTime(DateTime time, List<Message> results)
	{
		// Expiry is an engine lifecycle transition. Keeping a second implementation here previously
		// omitted its margin release and only visited securities with an emulation helper already made.
		_engine.ProcessTime(time, results);

		// Emulation handles stored candles
		foreach (var (secId, emulator) in _securityEmulators)
		{
			foreach (var candle in emulator.ProcessStoredCandles(time, results) ?? [])
			{
				// The prices the bar recorded go into the book first, and the bar is handed over
				// after them: that is the order a live feed has, where the prints are what the bar
				// is made of and the bar is declared finished only once they have all arrived. What
				// those prices did to a resting order and to an open position is therefore reported
				// before the bar did it.
				ReplayCandle(secId, emulator, candle, time, results);
				_engine.AddPositionRevaluations(time, results);
				results.Add(candle);
			}

			// Past the end of its history the security has no market: nothing trades at a price the history will never update.
			if (emulator.TryCloseMarket(time))
				LogInfo("History of {0} ran out: its market is closed at {1:O}.", secId, time);
		}
	}

	/// <summary>
	/// Process each close and order arrival before the incoming market event. Publishing a close
	/// can enqueue another order due within the same gap, so choose the next time after delivery.
	/// </summary>
	private async ValueTask<bool> AdvanceTimeAsync(DateTime time, CancellationToken cancellationToken)
	{
		while (true)
		{
			DateTime? next = _pendingOrders.TryPeek(out var pending, out _) && pending.LocalTime <= time
				? pending.LocalTime
				: null;

			foreach (var (_, emulator) in _securityEmulators)
			{
				if (emulator.NextStoredCandleReleaseTime is DateTime close && close <= time && (next is null || close < next))
					next = close;
			}

			if (next is not DateTime due)
				return true;

			var batch = new List<Message>();
			ProcessTime(due, batch);
			while (_pendingOrders.TryPeek(out var order, out _) && order.LocalTime == due)
			{
				_pendingOrders.Dequeue();
				ProcessOrderRequest(order, batch);
			}

			await ApplyCommissionsAsync(batch, cancellationToken);
			if (!await PublishResultsAsync(batch, cancellationToken))
				return false;
		}
	}

	private void Reset()
	{
		_resetVersion++;
		_securityEmulators.Clear();
		_pendingOrders.Clear();
		_currentTime = default;
		_lastInputTime = default;

		// Reset engine state (clears security states, portfolio manager, stop orders, id generators)
		var engineResults = new List<Message>();
		_engine.ProcessMessage(new ResetMessage(), engineResults);
		// engineResults will contain a ResetMessage from engine, which we ignore
		// since our caller already adds its own
	}

	/// <summary>
	/// Price every trade in this batch. Called once, where the batch leaves the emulator.
	/// </summary>
	private async ValueTask ApplyCommissionsAsync(List<Message> messages, CancellationToken cancellationToken)
	{
		for (var i = 0; i < messages.Count; i++)
		{
			if (messages[i] is ExecutionMessage exec && exec.DataType == DataType.Transactions && exec.TradeId is not null)
			{
				exec.Commission = await _commissionManager.ProcessAsync(exec, cancellationToken);
			}
		}
	}

	private static ExecutionMessage CreateOrderResponse(OrderRegisterMessage regMsg, OrderStates state,
		long? orderId = null, decimal? balance = null, decimal? volume = null, Exception error = null)
	{
		return new()
		{
			DataTypeEx = DataType.Transactions,
			SecurityId = regMsg.SecurityId,
			LocalTime = regMsg.LocalTime,
			ServerTime = regMsg.LocalTime,
			OriginalTransactionId = regMsg.TransactionId,
			OrderId = orderId,
			OrderState = state,
			Balance = balance,
			OrderVolume = volume ?? regMsg.Volume,
			OrderPrice = regMsg.Price,
			Side = regMsg.Side,
			PortfolioName = regMsg.PortfolioName,
			Error = error,
			HasOrderInfo = true,
		};
	}

	private static void AddPortfolioUpdate(EmulatedPortfolio portfolio, DateTime time, List<Message> results)
		=> results.Add(MatchingEngineAdapter.CreatePortfolioUpdate(portfolio, time));

	/// <inheritdoc />
	public IEnumerable<MessageTypeInfo> PossibleSupportedMessages { get; } =
	[
		MessageTypes.SecurityLookup.ToInfo(),
		MessageTypes.DataTypeLookup.ToInfo(),
		MessageTypes.BoardLookup.ToInfo(),
		MessageTypes.MarketData.ToInfo(),
		MessageTypes.PortfolioLookup.ToInfo(),
		MessageTypes.OrderStatus.ToInfo(),
		MessageTypes.OrderRegister.ToInfo(),
		MessageTypes.OrderCancel.ToInfo(),
		MessageTypes.OrderReplace.ToInfo(),
		MessageTypes.OrderGroupCancel.ToInfo(),
		MessageTypes.BoardState.ToInfo(),
		MessageTypes.Security.ToInfo(),
		MessageTypes.Portfolio.ToInfo(),
		MessageTypes.Board.ToInfo(),
		MessageTypes.Reset.ToInfo(),
		MessageTypes.QuoteChange.ToInfo(),
		MessageTypes.Level1Change.ToInfo(),
		MessageTypes.EmulationState.ToInfo(),
		HistoryMessageTypes.CommissionRule.ToInfo(),
	];

	/// <summary>
	/// Send out message.
	/// </summary>
	public ValueTask SendOutMessageAsync(Message message, CancellationToken cancellationToken)
		=> NewOutMessageAsync.InvokeAsync(message, cancellationToken);
}

/// <summary>
/// Security-specific emulator state.
/// Handles emulation-specific logic: tick→orderbook, L1→orderbook, candle storage, price limits.
/// </summary>
internal class SecurityEmulator(MarketEmulator parent, MatchingEngineAdapter engine, SecurityId securityId)
{
	private sealed class StoredCandle(CandleMessage candle)
	{
		public CandleMessage Candle { get; } = candle;
		public bool IsOpenEmitted { get; set; }
		public bool IsHighEmitted { get; set; }
		public bool IsLowEmitted { get; set; }
	}

	private readonly MarketEmulator _parent = parent;
	private readonly MatchingEngineAdapter _engine = engine;
	private long? _depthSubscription;
	private long? _ticksSubscription;
	private long? _orderLogSubscription;
	private long? _candlesSubscription;
	private bool _candlesNonFinished;
	private readonly SortedDictionary<DateTime, List<StoredCandle>> _storedCandles = [];

	public SecurityId SecurityId { get; } = securityId;

	private SecurityState GetEngineState() => _engine.GetSecurityState(SecurityId);

	private bool _hasDepthData;
	private DateTime _lastPriceLimitDate;

	// Prices of the order book levels last synthesized from a tick, so they can be
	// replaced (not accumulated) when the next tick arrives.
	private decimal? _synthBidPrice;
	private decimal? _synthAskPrice;
	private (DataType Type, DateTime OpenTime, decimal Volume)? _liveCandle;

	// When the replay ran out of this security's history, until its market is closed.
	private DateTime? _historyEnd;

	// Ample liquidity for a synthesized level, so a marketable order fills fully in one trade
	// rather than partially against the fractional data volume.
	private const decimal EmulatedLevelVolume = 1_000_000_000m;

	public bool HasDepthSubscription => _depthSubscription.HasValue;
	public bool HasTicksSubscription => _ticksSubscription.HasValue;
	public bool HasPriceFeed => HasDepthSubscription || HasTicksSubscription || _orderLogSubscription.HasValue;

	/// <summary>
	/// True when order book was populated from candle data.
	/// </summary>
	public bool IsCandleMatchingMode { get; private set; }

	private void UpdatePriceLimits(decimal price, DateTime localTime, DateTime serverTime, List<Message> results)
	{
		if (_lastPriceLimitDate == localTime.Date)
			return;

		_lastPriceLimitDate = localTime.Date;

		var priceOffset = _parent.Settings.PriceLimitOffset;
		var priceStep = GetEngineState().PriceStep;

		var level1Msg = new Level1ChangeMessage
		{
			SecurityId = SecurityId,
			LocalTime = localTime,
			ServerTime = serverTime,
		}
		.Add(Level1Fields.MinPrice, ShrinkPrice((decimal)(price - priceOffset), priceStep))
		.Add(Level1Fields.MaxPrice, ShrinkPrice((decimal)(price + priceOffset), priceStep));

		results.Add(level1Msg);
	}

	private static decimal ShrinkPrice(decimal price, decimal step)
	{
		if (step == 0)
			return price;
		return (price / step).Round() * step;
	}

	public void ProcessMarketData(MarketDataMessage msg)
	{
		if (msg.IsSubscribe)
		{
			if (msg.DataType2 == DataType.MarketDepth)
				_depthSubscription = msg.TransactionId;
			else if (msg.DataType2 == DataType.Ticks)
				_ticksSubscription = msg.TransactionId;
			else if (msg.DataType2 == DataType.OrderLog)
				_orderLogSubscription = msg.TransactionId;
			else if (msg.DataType2.IsCandles)
			{
				_candlesSubscription = msg.TransactionId;
				_candlesNonFinished = !msg.IsFinishedOnly;
			}
		}
		else
		{
			if (_depthSubscription == msg.OriginalTransactionId)
				_depthSubscription = null;
			else if (_ticksSubscription == msg.OriginalTransactionId)
				_ticksSubscription = null;
			else if (_orderLogSubscription == msg.OriginalTransactionId)
				_orderLogSubscription = null;
			else if (_candlesSubscription == msg.OriginalTransactionId)
			{
				_candlesSubscription = null;
				_candlesNonFinished = false;
			}
		}
	}

	/// <summary>
	/// A quoted book replaces synthesized liquidity and ends candle matching mode.
	/// </summary>
	public void OnQuoteChange()
	{
		IsCandleMatchingMode = false;
		_hasDepthData = true;
		_liveCandle = null;
		RemoveSyntheticLevels();
	}

	public (decimal? bid, decimal? ask) ProcessLevel1(Level1ChangeMessage msg)
	{
		IsCandleMatchingMode = false;

		var bidPrice = (decimal?)msg.Changes.TryGetValue(Level1Fields.BestBidPrice);
		var askPrice = (decimal?)msg.Changes.TryGetValue(Level1Fields.BestAskPrice);
		var bidVol = (decimal?)msg.Changes.TryGetValue(Level1Fields.BestBidVolume);
		if (bidVol == 0) bidVol = null;
		bidVol ??= _parent.RandomProvider.NextVolume();

		var askVol = (decimal?)msg.Changes.TryGetValue(Level1Fields.BestAskVolume);
		if (askVol == 0) askVol = null;
		askVol ??= _parent.RandomProvider.NextVolume();

		var engineState = GetEngineState();
		bidPrice = UpdateQuote(Sides.Buy, bidPrice, ref _synthBidPrice);
		askPrice = UpdateQuote(Sides.Sell, askPrice, ref _synthAskPrice);
		engineState.UpdateSteps(bidPrice ?? askPrice ?? 0, bidVol.Value);

		if (bidPrice.HasValue || askPrice.HasValue)
			engineState.ReopenMarket();

		return (bidPrice, askPrice);

		// Omitted fields leave the book alone. Zero clears only the synthetic liquidity.
		decimal? UpdateQuote(Sides side, decimal? price, ref decimal? previous)
		{
			if (price is not decimal value)
				return null;

			_liveCandle = null;
			if (previous is decimal old && old != value)
				engineState.OrderBook.UpdateLevel(side, old, 0);

			if (value != 0)
				engineState.OrderBook.UpdateLevel(side, value, EmulatedLevelVolume);

			previous = value == 0 ? null : value;
			return previous;
		}
	}

	private (decimal bid, decimal ask) GetLevelVolumes(CandleMessage candle, OrderBook book)
	{
		if (candle is not { TotalVolume: > 0 } || _parent.Settings.IncreaseDepthVolume)
		{
			_liveCandle = null;
			return (EmulatedLevelVolume, EmulatedLevelVolume);
		}

		var volume = candle.TotalVolume;
		if (_parent.ReplayHistoricalCandles)
			return (volume, volume);

		var previous = _liveCandle;
		_liveCandle = (candle.DataType, candle.OpenTime, volume);
		if (previous is not { } last || last.Type != candle.DataType || last.OpenTime != candle.OpenTime)
			return (volume, volume);

		// Live updates carry cumulative volume. Move only the unconsumed market liquidity
		// to the new price. Our own resting orders stay on the book at their original prices.
		var delta = volume - last.Volume;
		return (Remaining(Sides.Buy, _synthBidPrice), Remaining(Sides.Sell, _synthAskPrice));

		decimal Remaining(Sides side, decimal? price)
		{
			var available = price is decimal p
				? book.GetVolumeAtPrice(side, p) - book.GetOrdersAtPrice(side, p).Sum(o => o.Balance)
				: 0m;

			return Math.Max(0m, available + delta);
		}
	}

	/// <summary>
	/// Move synthesized liquidity to a print when no depth data has been received.
	/// </summary>
	/// <param name="tick">The print.</param>
	/// <param name="candle">Source candle, or null for a trade tick.</param>
	/// <param name="results">Where the messages go.</param>
	public void ProcessTick(ExecutionMessage tick, CandleMessage candle, List<Message> results)
	{
		IsCandleMatchingMode = false;

		var tradePrice = tick.TradePrice ?? 0;
		var tradeVolume = tick.TradeVolume ?? 0m;
		if (tradeVolume == 0)
			tradeVolume = _parent.RandomProvider.NextVolume();

		var engineState = GetEngineState();
		engineState.UpdateSteps(tradePrice, tradeVolume);

		if (tradePrice > 0)
			UpdatePriceLimits(tradePrice, tick.LocalTime, tick.ServerTime, results);

		var priceStep = engineState.PriceStep;
		var spread = priceStep * _parent.Settings.SpreadSize;

		if (_hasDepthData || tradePrice <= 0)
			return;

		// Remove the levels synthesized from the previous tick so the book tracks the current
		// price instead of accumulating stale ones. Accumulation made the best bid/ask drift to
		// historical extremes, so market orders filled far from the market (buys far below, sells
		// far above). Clearing only the synthetic market volume (UpdateLevel with zero) leaves any
		// real resting orders at those prices untouched.
		var (bidVolume, askVolume) = GetLevelVolumes(candle, engineState.OrderBook);
		RemoveSyntheticLevels();

		engineState.ReopenMarket();

		// A print that names the side it traded on puts that side at its price and the other a spread
		// away. A print that names no side - every price replayed from a candle - says nothing about
		// which side was there: by default the spread is placed below it, and with IsSpreadCentered it
		// is split around it so a buy and a sell pay alike.
		decimal bidPrice, askPrice;

		if (tick.OriginSide is null && _parent.Settings.IsSpreadCentered)
		{
			var below = _parent.Settings.SpreadSize / 2;

			bidPrice = tradePrice - priceStep * below;
			askPrice = tradePrice + priceStep * (_parent.Settings.SpreadSize - below);
		}
		else if (tick.OriginSide?.Invert() == Sides.Buy)
		{
			bidPrice = tradePrice;
			askPrice = tradePrice + spread;
		}
		else
		{
			askPrice = tradePrice;
			bidPrice = tradePrice - spread;
		}

		if (bidPrice <= 0)
			bidPrice = tradePrice;

		if (askPrice <= 0)
			askPrice = tradePrice + (priceStep > 0 ? priceStep : tradePrice);

		engineState.OrderBook.UpdateLevel(Sides.Buy, bidPrice, bidVolume);
		engineState.OrderBook.UpdateLevel(Sides.Sell, askPrice, askVolume);

		_synthBidPrice = bidPrice;
		_synthAskPrice = askPrice;
	}

	private void RemoveSyntheticLevels()
	{
		var book = GetEngineState().OrderBook;

		if (_synthBidPrice is decimal bid)
			book.UpdateLevel(Sides.Buy, bid, 0);

		if (_synthAskPrice is decimal ask)
			book.UpdateLevel(Sides.Sell, ask, 0);

		_synthBidPrice = null;
		_synthAskPrice = null;
	}

	/// <summary>
	/// The replay holds no more history of this security.
	/// </summary>
	/// <param name="time">The moment of the replay at which it ran out.</param>
	public void EndHistory(DateTime time)
		=> _historyEnd = time;

	/// <summary>
	/// Close the market once the history is over: past the moment it ran out and past the release of the last bar it
	/// recorded, so an order sent on that bar still meets the prices the bar recorded.
	/// </summary>
	/// <param name="time">The current time.</param>
	/// <returns><see langword="true"/> when the market closed now.</returns>
	public bool TryCloseMarket(DateTime time)
	{
		if (_historyEnd is not DateTime end || time <= end || _storedCandles.Count > 0)
			return false;

		_historyEnd = null;

		// The synthesized levels leave with the rest of what the market offered.
		_synthBidPrice = null;
		_synthAskPrice = null;

		GetEngineState().CloseMarket();
		return true;
	}

	public void ProcessOrderLog(ExecutionMessage ol, List<Message> results)
	{
		IsCandleMatchingMode = false;

		// A subscriber to the order log gets every row of it, the trades among them.
		if (_orderLogSubscription.HasValue)
			results.Add(ol);

		if (ol.TradeId is not null)
			return;

		// A row of the book belongs to one of its two halves.
		if (ol.Side is not Sides side)
			return;

		var engineState = GetEngineState();
		engineState.UpdateSteps(ol.OrderPrice, ol.OrderVolume);
		engineState.ReopenMarket();

		if (ol.IsCancellation)
		{
			engineState.OrderBook.UpdateLevel(side, ol.OrderPrice, 0);
		}
		else
		{
			var currentVol = engineState.OrderBook.GetVolumeAtPrice(side, ol.OrderPrice);
			engineState.OrderBook.UpdateLevel(side, ol.OrderPrice, currentVol + (ol.OrderVolume ?? 0));
		}

		if (_depthSubscription.HasValue)
		{
			results.Add(engineState.OrderBook.ToMessage(ol.LocalTime, ol.ServerTime));
		}
	}

	public bool HasCandleSubscription => _candlesSubscription.HasValue;

	public CandleMessage GetLastStoredCandle()
	{
		if (_storedCandles.Count == 0)
			return null;

		var lastPair = _storedCandles.Last();
		return lastPair.Value.FirstOrDefault()?.Candle;
	}

	public void ProcessCandle(CandleMessage candle, List<Message> results)
	{
		GetEngineState().UpdateSteps(candle.ClosePrice, candle.TotalVolume);

		var candles = _storedCandles.SafeAdd(candle.OpenTime, key => []);
		candles.Add(new(candle));
	}

	/// <summary>
	/// The earliest moment at which a candle still held here becomes known, or <see langword="null"/>
	/// when none is held.
	/// </summary>
	public DateTime? NextStoredCandleReleaseTime
	{
		get
		{
			DateTime? next = null;

			foreach (var pair in _storedCandles)
			{
				foreach (var stored in pair.Value)
				{
					var releaseTime = GetReleaseTime(stored.Candle);

					if (next is null || releaseTime < next)
						next = releaseTime;
				}
			}

			return next;
		}
	}

	/// <summary>
	/// Release the candles that have closed by <paramref name="currentTime"/>, stamped with the moment
	/// they became known, and hand them back so the caller can put the prices each one recorded into
	/// the book before publishing it.
	/// </summary>
	public List<CandleMessage> ProcessStoredCandles(DateTime currentTime, List<Message> results)
	{
		if (_storedCandles.Count == 0)
			return null;

		var candleResults = new List<Message>();
		List<DateTime> toRemove = null;
		List<CandleMessage> released = null;

		foreach (var pair in _storedCandles)
		{
			if (pair.Key > currentTime)
				break;

			List<StoredCandle> completed = null;

			foreach (var stored in pair.Value)
			{
				var candle = stored.Candle;
				var isCompleted = IsCandleCompleted(candle, currentTime);

				if (_candlesNonFinished)
					AddDueActiveStates(stored, currentTime, isCompleted, candleResults);

				if (isCompleted)
				{
					completed ??= [];
					completed.Add(stored);
				}
			}

			if (completed is null)
				continue;

			// Change current time before completed candles are processed.
			candleResults.Add(new TimeMessage { LocalTime = currentTime });

			foreach (var stored in completed)
			{
				var finalCandle = stored.Candle.TypedClone();
				finalCandle.LocalTime = currentTime;

				(released ??= []).Add(finalCandle);
				pair.Value.Remove(stored);
			}

			if (pair.Value.Count == 0)
			{
				toRemove ??= [];
				toRemove.Add(pair.Key);
			}
		}

		if (toRemove is not null)
		{
			foreach (var key in toRemove)
				_storedCandles.Remove(key);
		}

		// A bar handed over after the history ran out moves the closing past it, so the order that bar prompts still meets its prices.
		if (released is not null && _historyEnd is DateTime end && end < currentTime)
			_historyEnd = currentTime;

		if (candleResults.Count == 0)
			return released;

		// A single trigger can release phases from several candle series, and each phase belongs to
		// the moment it stands for rather than to the trigger. Keep them chronological, after any
		// order/execution results the triggering message has already produced.
		var ordered = candleResults
			.OrderBy(message => message.LocalTime == default ? currentTime : message.LocalTime)
			.ToArray();

		results.AddRange(ordered);
		return released;
	}

	/// <summary>
	/// The moment a bar becomes known, which is its close. A bar that states no meaningful close -
	/// a non-time one supplied from outside, say - becomes known at the first instant after its open,
	/// which is the earliest moment anything can be said about it.
	/// </summary>
	private static DateTime GetReleaseTime(CandleMessage candle)
	{
		var openTime = candle.OpenTime != default ? candle.OpenTime : candle.LocalTime;
		var closeTime = candle.CloseTime;

		return closeTime != default && closeTime > openTime
			? closeTime
			: openTime.AddTicks(1);
	}

	private static bool IsCandleCompleted(CandleMessage candle, DateTime currentTime)
		=> GetReleaseTime(candle) <= currentTime;

	private static bool IsActiveStateDue(DateTime stateTime, DateTime currentTime, bool isCompleted)
		=> stateTime < currentTime || (isCompleted && stateTime <= currentTime);

	private static CandleMessage CreateOpenState(CandleMessage candle, DateTime openTime)
	{
		var openState = candle.TypedClone();
		openState.State = CandleStates.Active;
		openState.HighPrice = openState.LowPrice = openState.ClosePrice = openState.OpenPrice;
		openState.LocalTime = openTime;
		return openState;
	}

	private static void AddDueActiveStates(StoredCandle stored, DateTime currentTime, bool isCompleted, List<Message> results)
	{
		var candle = stored.Candle;
		var openTime = candle.OpenTime != default ? candle.OpenTime : candle.LocalTime;
		var highTime = candle.HighTime != default ? candle.HighTime : openTime;
		var lowTime = candle.LowTime != default ? candle.LowTime : openTime;

		if (!stored.IsOpenEmitted && IsActiveStateDue(openTime, currentTime, isCompleted))
		{
			stored.IsOpenEmitted = true;
			results.Add(CreateOpenState(candle, openTime));
		}

		// A state carries the extremes that had printed by the time it is stamped with, and no others:
		// one carrying an extreme that prints later shows a strategy a move before it happened.
		if (!stored.IsHighEmitted && IsActiveStateDue(highTime, currentTime, isCompleted))
		{
			stored.IsHighEmitted = true;

			var highState = CreateOpenState(candle, openTime);
			highState.HighPrice = candle.HighPrice;

			if (lowTime <= highTime)
				highState.LowPrice = candle.LowPrice;

			highState.LocalTime = highTime;
			results.Add(highState);
		}

		if (!stored.IsLowEmitted && IsActiveStateDue(lowTime, currentTime, isCompleted))
		{
			stored.IsLowEmitted = true;

			var lowState = CreateOpenState(candle, openTime);
			lowState.LowPrice = candle.LowPrice;

			if (highTime <= lowTime)
				lowState.HighPrice = candle.HighPrice;

			lowState.LocalTime = lowTime;
			results.Add(lowState);
		}
	}

}
