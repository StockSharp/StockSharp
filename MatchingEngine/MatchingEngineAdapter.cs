namespace StockSharp.MatchingEngine;

using System.Threading.Tasks;

using StockSharp.Localization;

/// <summary>
/// Message-based matching engine adapter.
/// Contains pure matching logic without emulation (no random, no candle matching, no commissions).
/// Implements <see cref="IMessageTransport"/> for message-based integration.
/// </summary>
public class MatchingEngineAdapter : IMessageTransport
{
	private readonly Dictionary<SecurityId, SecurityState> _securityStates = [];
	private readonly EmulatedPortfolioManager _portfolioManager = new();
	private readonly StopOrderManager _stopOrderManager = new();

	// The floating profit each position was last reported with; a position is reported again only when it moves.
	private readonly Dictionary<PositionInfo, decimal> _reportedUnrealizedPnL = [];

	private IncrementalIdGenerator _orderIdGenerator = new();
	private IncrementalIdGenerator _tradeIdGenerator = new();

	private DateTime _currentTime;
	private DateTime _lastInputTime;

	/// <summary>
	/// Initializes a new instance.
	/// </summary>
	public MatchingEngineAdapter()
	{
		_portfolioManager.MarginController = new MarginController();

		// Open positions are revalued against the engine's own order books.
		_portfolioManager.MarkPrices = new BookMarkPrices(this);
	}

	/// <summary>
	/// Matching engine settings.
	/// </summary>
	public MatchingEngineSettings Settings { get; } = new();

	/// <summary>
	/// Order ID generator.
	/// </summary>
	public IncrementalIdGenerator OrderIdGenerator
	{
		get => _orderIdGenerator;
		set => _orderIdGenerator = value ?? throw new ArgumentNullException(nameof(value));
	}

	/// <summary>
	/// Trade ID generator.
	/// </summary>
	public IncrementalIdGenerator TradeIdGenerator
	{
		get => _tradeIdGenerator;
		set => _tradeIdGenerator = value ?? throw new ArgumentNullException(nameof(value));
	}

	/// <summary>
	/// Portfolio manager for handling portfolio state.
	/// </summary>
	public virtual EmulatedPortfolioManager PortfolioManager => _portfolioManager;

	/// <summary>
	/// Forgets the book stated so far for <paramref name="securityId"/>, so an incremental feed has
	/// to state a whole one again before its increments are folded in. Used when a venue has gone
	/// quiet on depth: what it sends after the break describes a market its old base no longer holds.
	/// </summary>
	/// <param name="securityId">Security whose stated book is forgotten.</param>
	public void ForgetBook(SecurityId securityId)
	{
		if (_securityStates.TryGetValue(securityId, out var state))
			state.ForgetBook();
	}

	/// <summary>
	/// Every security the venue has stated a definition for.
	/// </summary>
	/// <remarks>
	/// The engine is told what an instrument is before anything is matched on it, so this is the
	/// list of what the venue trades - and the answer to a client asking the same question.
	/// </remarks>
	public IEnumerable<SecurityMessage> Securities
		=> _securityStates.Values.Select(s => s.Definition).Where(d => d is not null);

	/// <summary>
	/// Stop order manager (read-only access).
	/// </summary>
	public IStopOrderManager StopOrderManager => _stopOrderManager;

	/// <summary>
	/// Transaction id generator for internal use (group cancel, close positions).
	/// </summary>
	public IdGenerator TransactionIdGenerator { get; set; } = new IncrementalIdGenerator();

	/// <inheritdoc />
	public event Func<Message, CancellationToken, ValueTask> NewOutMessageAsync;

	/// <summary>
	/// Get or create security state for the given security.
	/// </summary>
	public SecurityState GetSecurityState(SecurityId securityId)
	{
		securityId.GetHashCode(); // force caching

		if (!_securityStates.TryGetValue(securityId, out var state))
		{
			state = new SecurityState(securityId);
			_securityStates[securityId] = state;
		}

		return state;
	}

	/// <summary>
	/// Reject zero trade prices before the engine or emulator processes any part of the message.
	/// A zero bid or ask clears a quote and is valid.
	/// </summary>
	public static void ValidateTradePrices(Message message)
	{
		ArgumentNullException.ThrowIfNull(message);

		switch (message)
		{
			case ExecutionMessage { TradePrice: 0 } tick when tick.DataType == DataType.Ticks:
				throw ZeroPrice(tick.SecurityId, nameof(tick.TradePrice));
			case Level1ChangeMessage level1 when level1.TryGetDecimal(Level1Fields.LastTradePrice) == 0:
				throw ZeroPrice(level1.SecurityId, nameof(Level1Fields.LastTradePrice));
			case CandleMessage candle:
				if (candle.OpenPrice == 0)
					throw ZeroPrice(candle.SecurityId, nameof(candle.OpenPrice));
				if (candle.HighPrice == 0)
					throw ZeroPrice(candle.SecurityId, nameof(candle.HighPrice));
				if (candle.LowPrice == 0)
					throw ZeroPrice(candle.SecurityId, nameof(candle.LowPrice));
				if (candle.ClosePrice == 0)
					throw ZeroPrice(candle.SecurityId, nameof(candle.ClosePrice));
				break;
		}
	}

	private static ArgumentOutOfRangeException ZeroPrice(SecurityId securityId, string field)
		=> new(field, 0m, $"{securityId}: {LocalizedStrings.ZeroPrice}");

	/// <inheritdoc />
	async ValueTask IMessageTransport.SendInMessageAsync(Message message, CancellationToken cancellationToken)
	{
		ValidateTradePrices(message);

		var isSystem = message.Type == MessageTypes.Reset || message is BaseConnectionMessage;
		var hasTime = message.LocalTime != default;

		if (!isSystem && hasTime)
		{
			if (_lastInputTime != default && message.LocalTime < _lastInputTime)
				throw new InvalidOperationException($"Message {message.Type} time {message.LocalTime:O} is less than current engine time {_lastInputTime:O}");

			_lastInputTime = message.LocalTime;
		}

		var results = new List<Message>();

		try
		{
			ProcessMessage(message, results);
			AddPositionRevaluations(message.LocalTime, results);
		}
		catch (Exception ex)
		{
			results.Add(ex.ToErrorMessage());
		}

		foreach (var msg in results)
		{
			_currentTime = msg.LocalTime;
			await SendOutMessageAsync(msg, cancellationToken);
		}
	}

	/// <summary>
	/// Process a message and collect results. Can be called directly (without async dispatch).
	/// </summary>
	public void ProcessMessage(Message message, List<Message> results)
	{
		switch (message.Type)
		{
			case MessageTypes.Reset:
				Reset(results);
				break;

			case MessageTypes.Time:
				ProcessTime(message.LocalTime, results);
				break;

			case MessageTypes.QuoteChange:
				var quoteMsg = (QuoteChangeMessage)message;
				GetSecurityState(quoteMsg.SecurityId).ProcessQuoteChange(quoteMsg, results);
				break;

			case MessageTypes.Level1Change:
			{
				var l1Msg = (Level1ChangeMessage)message;
				ProcessLevel1(l1Msg, results);
				if (l1Msg.TryGetDecimal(Level1Fields.LastTradePrice) is { } l1LastPrice)
					CheckStopOrders(l1Msg.SecurityId, l1LastPrice, l1Msg.LocalTime, results);
				break;
			}

			case MessageTypes.Execution:
				ProcessExecution((ExecutionMessage)message, results);
				break;

			case MessageTypes.OrderRegister:
				ProcessOrderRegister((OrderRegisterMessage)message, results);
				break;

			case MessageTypes.OrderCancel:
				ProcessOrderCancel((OrderCancelMessage)message, results);
				break;

			case MessageTypes.OrderReplace:
				ProcessOrderReplace((OrderReplaceMessage)message, results);
				break;

			case MessageTypes.OrderGroupCancel:
				ProcessOrderGroupCancel((OrderGroupCancelMessage)message, results);
				break;

			case MessageTypes.OrderStatus:
				ProcessOrderStatus((OrderStatusMessage)message, results);
				break;

			case MessageTypes.PortfolioLookup:
				ProcessPortfolioLookup((PortfolioLookupMessage)message, results);
				break;

			case MessageTypes.Security:
				var secMsg = (SecurityMessage)message;
				GetSecurityState(secMsg.SecurityId).ProcessSecurity(secMsg);
				break;

			case MessageTypes.PositionChange:
				ProcessPositionChange((PositionChangeMessage)message, results);
				break;

			case MessageTypes.MarketData:
				var mdMsg = (MarketDataMessage)message;
				if (!mdMsg.SecurityId.IsAllSecurity())
					GetSecurityState(mdMsg.SecurityId).ProcessMarketData(mdMsg);
				break;
		}

		// Process time-based events (expired orders)
		ProcessTime(message.LocalTime, results);
	}

	private void ProcessLevel1(Level1ChangeMessage msg, List<Message> results)
	{
		var state = GetSecurityState(msg.SecurityId);

		// A quote says where the market is and nothing about what rests behind it, so the only thing
		// the engine takes from one is whether the instrument may be traded at all.
		if (msg.Changes.TryGetValue(Level1Fields.State) is SecurityStates tradingState)
			state.ProcessTradingState(tradingState);
	}

	// Tells an order the engine is being told about from one it is being asked to place. Only the
	// side that already holds it can say all three: that it is active, the identity it is known by,
	// and how much of it is left.
	private static bool IsAlreadyActive(ExecutionMessage execMsg)
		=> execMsg.OrderState == OrderStates.Active
			&& AdoptedTransactionId(execMsg) != 0
			&& execMsg.Balance is > 0;

	// Which field carries the registration id depends on what the report is. The row that
	// registered the order carries it as its own transaction; a later state report carries it as
	// the transaction it answers. Both describe the same order, and reading only one of them would
	// leave the other quietly treated as a fresh request.
	private static long AdoptedTransactionId(ExecutionMessage execMsg)
		=> execMsg.OriginalTransactionId != 0 ? execMsg.OriginalTransactionId : execMsg.TransactionId;

	/// <summary>
	/// Takes an order that is already standing somewhere else into this book, exactly as it is.
	/// </summary>
	/// <remarks>
	/// Nothing is reported back: the order was not registered here, so there is no request to
	/// answer, and an owner that receives a registration report for an order it has held for hours
	/// would reasonably treat it as a new one. Margin is reserved for what is left of it, because
	/// the account is carrying that exposure whether or not this process was running when it was
	/// placed. An identity already in the book is left alone rather than duplicated - being told
	/// twice about the same order is ordinary, and the second telling must change nothing.
	/// </remarks>
	private void AdoptActiveOrder(ExecutionMessage execMsg, Sides side, List<Message> results)
	{
		var state = GetSecurityState(execMsg.SecurityId);

		var transactionId = AdoptedTransactionId(execMsg);

		if (state.OrderManager.TryGetOrder(transactionId, out _))
			return;

		var order = new EmulatorOrder
		{
			TransactionId = transactionId,
			OrderId = execMsg.OrderId,
			Side = side,
			Price = execMsg.OrderPrice,
			Volume = execMsg.OrderVolume ?? execMsg.Balance.Value,
			Balance = execMsg.Balance.Value,
			PortfolioName = execMsg.PortfolioName,
			TimeInForce = execMsg.TimeInForce,
			OrderType = execMsg.OrderType ?? OrderTypes.Limit,
			ExpiryDate = execMsg.ExpiryDate,
			ServerTime = execMsg.ServerTime,
			LocalTime = execMsg.LocalTime,
			MarginPrice = execMsg.OrderPrice,
		};

		state.OrderBook.AddQuote(order);
		state.OrderManager.RegisterOrder(order, execMsg.LocalTime);

		if (!execMsg.PortfolioName.IsEmpty())
		{
			var portfolio = GetPortfolio(execMsg.PortfolioName);
			portfolio.ProcessOrderRegistration(execMsg.SecurityId, order.Side, order.Balance, order.Price);
			AddPortfolioUpdate(portfolio, execMsg.LocalTime, results);
		}

		if (state.HasDepthSubscription)
			results.Add(state.OrderBook.ToMessage(execMsg.LocalTime, execMsg.ServerTime));
	}

	private void ProcessExecution(ExecutionMessage execMsg, List<Message> results)
	{
		if (execMsg.DataType == DataType.Transactions && execMsg.HasOrderInfo())
		{
			// An order that is already live elsewhere arrives as state, not as a request. Putting
			// it through registration would charge the account a second time for something it
			// already owns, hand it a new identity, and cross it against the book on the way in -
			// the engine would then be holding an order that does not exist anywhere else.
			// Everything below treats the message as an order, and an order naming no side can
			// neither join a book that has two halves nor be placed into one. Nothing downstream
			// can pick one, and picking one here would place an order nobody asked for.
			if (execMsg.Side is not Sides side)
			{
				var fail = execMsg.TransactionId.CreateOrderReply(execMsg.LocalTime);

				fail.SecurityId = execMsg.SecurityId;
				fail.PortfolioName = execMsg.PortfolioName;
				fail.OrderState = OrderStates.Failed;
				fail.Error = new InvalidOperationException($"Order {execMsg.TransactionId}: {nameof(execMsg.Side)} is not specified.");

				results.Add(fail);
				return;
			}

			if (IsAlreadyActive(execMsg))
			{
				AdoptActiveOrder(execMsg, side, results);
				return;
			}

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
			ProcessOrderRegister(regMsg, results);
		}
		else if (execMsg.DataType == DataType.Ticks)
		{
			// A print is news about a trade that happened, not about the book: it says nothing about
			// what is resting behind the touch, so the book it is matched against is left alone.
			if (execMsg.TradePrice is { } tickPrice)
				CheckStopOrders(execMsg.SecurityId, tickPrice, execMsg.LocalTime, results);
		}
	}

	/// <summary>
	/// Process order registration.
	/// </summary>
	public void ProcessOrderRegister(OrderRegisterMessage regMsg, List<Message> results)
	{
		// Intercept conditional (stop) orders
		if (regMsg.OrderType == OrderTypes.Conditional)
		{
			var stopInfo = CreateStopInfo(regMsg, out var stopError);

			if (stopInfo is not null)
			{
				RegisterStopOrder(regMsg, stopInfo, results);
				return;
			}

			if (stopError is not null)
			{
				results.Add(CreateOrderResponse(regMsg, OrderStates.Failed, error: new InvalidOperationException(stopError)));
				return;
			}
		}

		var state = GetSecurityState(regMsg.SecurityId);
		var portfolio = GetPortfolio(regMsg.PortfolioName);
		var serverTime = regMsg.LocalTime;

		// Validate registration
		var chargedPrice = GetChargedPrice(regMsg, state);
		var error = ValidateRegistration(regMsg, chargedPrice);
		if (error != null)
		{
			results.Add(CreateOrderResponse(regMsg, OrderStates.Failed, error: error));
			return;
		}

		// Publish acceptance before fills so even a fully matched order has a registration event.
		var replyMsg = CreateOrderResponse(regMsg, OrderStates.Active, balance: regMsg.Volume);
		results.Add(replyMsg);

		// The account is held at the price the registration was checked against: a limit can never
		// trade past the price it names, and a market order is checked against the best it would take.
		var marginPrice = chargedPrice ?? 0m;

		// Create emulator order
		var order = new EmulatorOrder
		{
			TransactionId = regMsg.TransactionId,
			Side = regMsg.Side,
			Price = regMsg.Price,
			Balance = regMsg.Volume,
			Volume = regMsg.Volume,
			PortfolioName = regMsg.PortfolioName,
			TimeInForce = regMsg.TimeInForce,
			OrderType = regMsg.OrderType,
			PostOnly = regMsg.PostOnly ?? false,
			ExpiryDate = regMsg.TillDate,
			ServerTime = serverTime,
			LocalTime = regMsg.LocalTime,
			MarginPrice = marginPrice,
		};

		// Assign order ID
		var orderId = OrderIdGenerator.GetNextId();
		order.OrderId = orderId;

		// Check PostOnly BEFORE blocking funds
		var matcher = new OrderMatcher();
		if (order.PostOnly && matcher.WouldCross(order, state.OrderBook))
		{
			replyMsg.Balance = regMsg.Volume;
			replyMsg.OrderVolume = regMsg.Volume;
			replyMsg.OrderState = OrderStates.Done;
			return;
		}

		// An order that is already past its lifetime never becomes live and therefore never reserves
		// funds or reaches the matcher. Letting it trade first and changing the first Active row to Done
		// would also publish a terminal state before the fills that supposedly produced it.
		if (regMsg.TillDate is DateTime till && till <= regMsg.LocalTime)
		{
			replyMsg.Balance = regMsg.Volume;
			replyMsg.OrderVolume = regMsg.Volume;
			replyMsg.OrderState = OrderStates.Done;
			return;
		}

		// Increase depth volume if needed
		if (Settings.IncreaseDepthVolume)
		{
			IncreaseDepthVolumeIfNeeded(regMsg, state);
		}

		portfolio.ProcessOrderRegistration(regMsg.SecurityId, regMsg.Side, regMsg.Volume, marginPrice);

		// Portfolio change message after order registration
		AddPortfolioUpdate(portfolio, regMsg.LocalTime, results);

		// Match order against order book
		var matchSettings = new MatchingSettings
		{
			PriceStep = state.PriceStep,
			VolumeStep = state.VolumeStep,
		};

		var matchResult = matcher.Match(order, state.OrderBook, matchSettings);

		// Process result
		EmitRegistrationResult(regMsg, order, matchResult, replyMsg, null, results);
	}

	/// <summary>
	/// Turn a match into the messages it owes: the order rows, the trades, the maker side of each
	/// fill, the positions and the portfolio updates.
	/// </summary>
	/// <remarks>
	/// Shared with emulation. How a match was decided differs; what it owes does not.
	/// </remarks>
	/// <param name="regMsg">The registration this is answering.</param>
	/// <param name="order">The order as the matcher saw it.</param>
	/// <param name="matchResult">What the matcher decided.</param>
	/// <param name="replyMsg">The acceptance row already published, mutated when the order ends here.</param>
	/// <param name="chargeCommission">Prices a trade before the position is booked from it, or null.</param>
	/// <param name="results">Where the messages go.</param>
	public void EmitRegistrationResult(
		OrderRegisterMessage regMsg,
		EmulatorOrder order,
		MatchResult matchResult,
		ExecutionMessage replyMsg,
		Func<ExecutionMessage, decimal?> chargeCommission,
		List<Message> results)
	{
		var state = GetSecurityState(regMsg.SecurityId);
		var portfolio = GetPortfolio(regMsg.PortfolioName);
		var serverTime = regMsg.LocalTime;
		var orderId = order.OrderId;
		var marginPrice = order.MarginPrice;

		if (matchResult.IsRejected)
		{
			portfolio.ProcessOrderCancellation(regMsg.SecurityId, regMsg.Side, regMsg.Volume, marginPrice);

			replyMsg.OrderState = OrderStates.Done;
			replyMsg.Balance = regMsg.Volume;
			replyMsg.OrderVolume = regMsg.Volume;
			replyMsg.Error = new InvalidOperationException(matchResult.RejectionReason);
			return;
		}

		replyMsg.OrderId = orderId;

		var isIOC = regMsg.TimeInForce == TimeInForce.CancelBalance;
		var isFOK = regMsg.TimeInForce == TimeInForce.MatchOrCancel;
		// A market order names no price, so nothing of it can rest in the book: what the book could
		// not fill is cancelled with the order, the same way as for IOC and FOK.
		var isMarket = regMsg.OrderType == OrderTypes.Market;
		var hasTrades = matchResult.Trades.Count > 0;

		var marketPrice = regMsg.Side == Sides.Buy
			? state.OrderBook.BestAsk?.price
			: state.OrderBook.BestBid?.price;

		// For IOC/FOK with trades, send Done message BEFORE trades
		// Generate trades
		foreach (var trade in matchResult.Trades)
		{
			var tradeId = TradeIdGenerator.GetNextId();

			var tradeMsg = new ExecutionMessage
			{
				DataTypeEx = DataType.Transactions,
				SecurityId = regMsg.SecurityId,
				LocalTime = regMsg.LocalTime,
				ServerTime = serverTime,
				OriginalTransactionId = regMsg.TransactionId,
				OrderId = orderId,
				TradeId = tradeId,
				TradePrice = trade.Price,
				TradeVolume = trade.Volume,
				Side = regMsg.Side,
				PortfolioName = regMsg.PortfolioName,
				MarketPrice = marketPrice,
			};

			tradeMsg.Commission = chargeCommission?.Invoke(tradeMsg);

			portfolio.ProcessTrade(
				regMsg.SecurityId, regMsg.Side, trade.Price, trade.Volume, tradeMsg.Commission, order.MarginPrice);

			// The fill before the state it produced: a reader releasing per-order state on a final
			// state must still hold it when the trade arrives.
			results.Add(tradeMsg);

			// Position change. Named after the traded instrument, not money: the value carried
			// here is a lot quantity, and the account's cash follows on its own row just below.
			results.Add(CreatePositionUpdate(portfolio, regMsg.SecurityId, serverTime, regMsg.LocalTime));

			AddPortfolioUpdate(portfolio, regMsg.LocalTime, results);

			// Generate trades for the resting orders this trade actually took from
			foreach (var fill in trade.CounterFills)
			{
				var counterOrder = fill.Order;

				if (!counterOrder.IsUserOrder)
					continue;

				var counterPortfolio = GetPortfolio(counterOrder.PortfolioName);

				var counterMarketPrice = counterOrder.Side == Sides.Buy
					? state.OrderBook.BestAsk?.price
					: state.OrderBook.BestBid?.price;

				var counterTradeMsg = new ExecutionMessage
				{
					DataTypeEx = DataType.Transactions,
					SecurityId = regMsg.SecurityId,
					LocalTime = regMsg.LocalTime,
					ServerTime = serverTime,
					OriginalTransactionId = counterOrder.TransactionId,
					OrderId = counterOrder.OrderId,
					TradeId = tradeId,
					TradePrice = trade.Price,
					TradeVolume = fill.Volume,
					Side = counterOrder.Side,
					PortfolioName = counterOrder.PortfolioName,
					MarketPrice = counterMarketPrice,
				};

				// Both halves of a fill are trades and both book a position, so both are priced
				// through the same seam; what it charges either side is its own business.
				counterTradeMsg.Commission = chargeCommission?.Invoke(counterTradeMsg);

				counterPortfolio.ProcessTrade(
					regMsg.SecurityId, counterOrder.Side, trade.Price, fill.Volume, counterTradeMsg.Commission, counterOrder.MarginPrice);

				results.Add(counterTradeMsg);

				// The maker's state follows its trade, the same order the taker's rows use.
				results.Add(new ExecutionMessage
				{
					DataTypeEx = DataType.Transactions,
					LocalTime = regMsg.LocalTime,
					ServerTime = serverTime,
					SecurityId = regMsg.SecurityId,
					OrderId = counterOrder.OrderId,
					OriginalTransactionId = counterOrder.TransactionId,
					Balance = fill.Remaining,
					OrderVolume = counterOrder.Volume,
					OrderState = fill.Remaining <= 0 ? OrderStates.Done : OrderStates.Active,
					Side = counterOrder.Side,
					PortfolioName = counterOrder.PortfolioName,
					HasOrderInfo = true,
				});

				results.Add(CreatePositionUpdate(counterPortfolio, regMsg.SecurityId, serverTime, regMsg.LocalTime));

				AddPortfolioUpdate(counterPortfolio, regMsg.LocalTime, results);

				// A maker consumed in full leaves the book; it must leave the active orders with it.
				if (fill.Remaining <= 0)
					state.OrderManager.TryRemoveOrder(counterOrder.TransactionId, out _);
			}
		}

		// The matcher can sweep several price levels, but they are fills of one order and produce one
		// state transition. Publishing the final state after every level finishes the order more than
		// once and claims it is already done while later fills are still being delivered.
		if (!isIOC && !isFOK && hasTrades)
		{
			results.Add(new ExecutionMessage
			{
				DataTypeEx = DataType.Transactions,
				LocalTime = regMsg.LocalTime,
				ServerTime = serverTime,
				SecurityId = regMsg.SecurityId,
				OrderId = orderId,
				OriginalTransactionId = regMsg.TransactionId,
				Balance = matchResult.RemainingVolume,
				OrderVolume = regMsg.Volume,
				OrderState = matchResult.FinalState,
				Side = regMsg.Side,
				PortfolioName = regMsg.PortfolioName,
				HasOrderInfo = true,
			});
		}

		// After the fills, not before them - see the taker rows above.
		if ((isIOC || isFOK) && hasTrades)
		{
			results.Add(new ExecutionMessage
			{
				LocalTime = regMsg.LocalTime,
				SecurityId = regMsg.SecurityId,
				OrderId = orderId,
				OriginalTransactionId = regMsg.TransactionId,
				Balance = matchResult.RemainingVolume,
				OrderVolume = regMsg.Volume,
				OrderState = OrderStates.Done,
				Side = regMsg.Side,
				PortfolioName = regMsg.PortfolioName,
				DataTypeEx = DataType.Transactions,
				HasOrderInfo = true,
				ServerTime = serverTime,
			});
		}

		// Handle the cancelled portion of an order that cannot rest
		var isCancelled = matchResult.FinalState == OrderStates.Done && matchResult.RemainingVolume > 0;

		if ((isIOC || isFOK || isMarket) && isCancelled)
		{
			if (!hasTrades)
			{
				results.Add(new ExecutionMessage
				{
					LocalTime = regMsg.LocalTime,
					SecurityId = regMsg.SecurityId,
					OrderId = orderId,
					OriginalTransactionId = regMsg.TransactionId,
					Balance = matchResult.RemainingVolume,
					OrderVolume = regMsg.Volume,
					OrderState = OrderStates.Done,
					Side = regMsg.Side,
					PortfolioName = regMsg.PortfolioName,
					DataTypeEx = DataType.Transactions,
					HasOrderInfo = true,
					ServerTime = serverTime,
				});
			}

			portfolio.ProcessOrderCancellation(regMsg.SecurityId, regMsg.Side, matchResult.RemainingVolume, marginPrice);
			AddPortfolioUpdate(portfolio, regMsg.LocalTime, results);
		}
		else if (matchResult.Trades.Count == 0)
		{
			replyMsg.OrderState = matchResult.FinalState;
			if (matchResult.FinalState != OrderStates.Active)
			{
				replyMsg.Balance = matchResult.RemainingVolume;
				replyMsg.OrderVolume = regMsg.Volume;
			}
		}

		// Add to order book if needed
		if (matchResult.ShouldPlaceInBook && matchResult.RemainingVolume > 0)
		{
			if (regMsg.TillDate.HasValue && regMsg.TillDate.Value <= regMsg.LocalTime)
			{
				replyMsg.OrderState = OrderStates.Done;
				replyMsg.Balance = matchResult.RemainingVolume;
				replyMsg.OrderVolume = regMsg.Volume;

				portfolio.ProcessOrderCancellation(regMsg.SecurityId, regMsg.Side, matchResult.RemainingVolume, marginPrice);
				AddPortfolioUpdate(portfolio, regMsg.LocalTime, results);
			}
			else
			{
				order.Balance = matchResult.RemainingVolume;
				state.OrderBook.AddQuote(order);
				state.OrderManager.RegisterOrder(order, regMsg.LocalTime);
			}
		}

		// Send depth update
		if (state.HasDepthSubscription)
		{
			results.Add(state.OrderBook.ToMessage(regMsg.LocalTime, serverTime));
		}
	}


	/// <summary>
	/// Process order cancellation.
	/// </summary>
	public void ProcessOrderCancel(OrderCancelMessage cancelMsg, List<Message> results)
	{
		var state = GetSecurityState(cancelMsg.SecurityId);
		var serverTime = cancelMsg.LocalTime;

		// Try cancelling stop order first
		if (_stopOrderManager.Cancel(cancelMsg.OriginalTransactionId, out var cancelledStopInfo))
		{
			// A stop that was taken back and one the market reached both end Done on the same
			// transaction. What tells them apart is the instrument and the balance left: a cancelled
			// stop never traded, so all of it is still outstanding.
			results.Add(new ExecutionMessage
			{
				DataTypeEx = DataType.Transactions,
				SecurityId = cancelledStopInfo.SecurityId,
				LocalTime = cancelMsg.LocalTime,
				ServerTime = serverTime,
				OriginalTransactionId = cancelMsg.OriginalTransactionId,
				PortfolioName = cancelledStopInfo.PortfolioName,
				OrderState = OrderStates.Done,
				Side = cancelledStopInfo.Side,
				OrderVolume = cancelledStopInfo.Volume,
				Balance = cancelledStopInfo.Volume,
				HasOrderInfo = true,
			});
			return;
		}

		if (!state.OrderManager.TryRemoveOrder(cancelMsg.OriginalTransactionId, out var order))
		{
			results.Add(new ExecutionMessage
			{
				DataTypeEx = DataType.Transactions,
				SecurityId = cancelMsg.SecurityId,
				LocalTime = cancelMsg.LocalTime,
				ServerTime = serverTime,
				OriginalTransactionId = cancelMsg.TransactionId,
				PortfolioName = cancelMsg.PortfolioName,
				OrderState = OrderStates.Failed,
				Error = new InvalidOperationException($"Order {cancelMsg.OriginalTransactionId} not found"),
				HasOrderInfo = true,
			});
			return;
		}

		state.OrderBook.RemoveQuote(order.TransactionId, order.Side, order.Price);

		var portfolio = GetPortfolio(order.PortfolioName);
		portfolio.ProcessOrderCancellation(cancelMsg.SecurityId, order.Side, order.Balance, order.MarginPrice);

		results.Add(new ExecutionMessage
		{
			DataTypeEx = DataType.Transactions,
			LocalTime = cancelMsg.LocalTime,
			ServerTime = serverTime,
			OriginalTransactionId = cancelMsg.OriginalTransactionId,
			PortfolioName = order.PortfolioName,
			OrderState = OrderStates.Done,
			Side = order.Side,
			Balance = order.Balance,
			OrderVolume = order.Volume,
			HasOrderInfo = true,
		});

		if (state.HasDepthSubscription)
		{
			results.Add(state.OrderBook.ToMessage(cancelMsg.LocalTime, serverTime));
		}

		AddPortfolioUpdate(portfolio, cancelMsg.LocalTime, results);
	}

	private void ProcessOrderReplace(OrderReplaceMessage replaceMsg, List<Message> results)
	{
		// Try stop order replace first
		if (_stopOrderManager.Cancel(replaceMsg.OriginalTransactionId, out var oldStopInfo))
		{
			results.Add(new ExecutionMessage
			{
				DataTypeEx = DataType.Transactions,
				HasOrderInfo = true,
				LocalTime = replaceMsg.LocalTime,
				ServerTime = replaceMsg.LocalTime,
				OriginalTransactionId = replaceMsg.OriginalTransactionId,
				PortfolioName = oldStopInfo.PortfolioName,
				OrderState = OrderStates.Done,
				Side = oldStopInfo.Side,
				Balance = oldStopInfo.Volume,
				OrderVolume = oldStopInfo.Volume,
			});

			var stopRegMsg = new OrderRegisterMessage
			{
				SecurityId = replaceMsg.SecurityId,
				LocalTime = replaceMsg.LocalTime,
				TransactionId = replaceMsg.TransactionId,
				Side = replaceMsg.Side,
				Volume = replaceMsg.Volume > 0 ? replaceMsg.Volume : oldStopInfo.Volume,
				OrderType = OrderTypes.Conditional,
				Condition = replaceMsg.Condition,
				PortfolioName = replaceMsg.PortfolioName ?? oldStopInfo.PortfolioName,
			};

			var newStopInfo = CreateStopInfo(stopRegMsg, out var stopError);

			if (newStopInfo is not null)
			{
				RegisterStopOrder(stopRegMsg, newStopInfo, results);
			}
			else if (stopError is not null)
			{
				results.Add(CreateOrderResponse(stopRegMsg, OrderStates.Failed, error: new InvalidOperationException(stopError)));
			}
			else
			{
				var regMsg = new OrderRegisterMessage
				{
					SecurityId = replaceMsg.SecurityId,
					LocalTime = replaceMsg.LocalTime,
					TransactionId = replaceMsg.TransactionId,
					Side = replaceMsg.Side,
					Price = replaceMsg.Price,
					Volume = replaceMsg.Volume > 0 ? replaceMsg.Volume : oldStopInfo.Volume,
					OrderType = replaceMsg.OrderType ?? OrderTypes.Limit,
					PortfolioName = replaceMsg.PortfolioName ?? oldStopInfo.PortfolioName,
					TimeInForce = replaceMsg.TimeInForce,
					PostOnly = replaceMsg.PostOnly,
					TillDate = replaceMsg.TillDate,
				};

				ProcessOrderRegister(regMsg, results);
			}
			return;
		}

		var state = GetSecurityState(replaceMsg.SecurityId);
		var serverTime = replaceMsg.LocalTime;

		// The order is only looked up here: nothing of it is given up until the replacement is known
		// to be good, so a refusal leaves the caller with the order it already had.
		if (!state.OrderManager.TryGetOrder(replaceMsg.OriginalTransactionId, out var oldOrder))
		{
			results.Add(new ExecutionMessage
			{
				DataTypeEx = DataType.Transactions,
				SecurityId = replaceMsg.SecurityId,
				LocalTime = replaceMsg.LocalTime,
				ServerTime = serverTime,
				OriginalTransactionId = replaceMsg.TransactionId,
				PortfolioName = replaceMsg.PortfolioName,
				OrderState = OrderStates.Failed,
				Error = new InvalidOperationException($"Order {replaceMsg.OriginalTransactionId} not found for replace"),
				HasOrderInfo = true,
			});
			return;
		}

		var portfolio = GetPortfolio(oldOrder.PortfolioName);

		var newRegMsg = new OrderRegisterMessage
		{
			SecurityId = replaceMsg.SecurityId,
			LocalTime = replaceMsg.LocalTime,
			TransactionId = replaceMsg.TransactionId,
			Side = replaceMsg.Side,
			Price = replaceMsg.Price,
			Volume = replaceMsg.Volume > 0 ? replaceMsg.Volume : oldOrder.Volume,
			OrderType = replaceMsg.OrderType ?? oldOrder.OrderType ?? OrderTypes.Limit,
			PortfolioName = replaceMsg.PortfolioName ?? oldOrder.PortfolioName,
			TimeInForce = replaceMsg.TimeInForce ?? oldOrder.TimeInForce,
			PostOnly = replaceMsg.PostOnly ?? oldOrder.PostOnly,
			TillDate = replaceMsg.TillDate ?? oldOrder.ExpiryDate,
		};

		// The replacement is checked with what the original holds already released, so the account is
		// not asked to fund both orders at once.
		portfolio.ProcessOrderCancellation(replaceMsg.SecurityId, oldOrder.Side, oldOrder.Balance, oldOrder.MarginPrice);

		if (ValidateRegistration(newRegMsg, GetChargedPrice(newRegMsg, state)) is { } error)
		{
			portfolio.ProcessOrderRegistration(replaceMsg.SecurityId, oldOrder.Side, oldOrder.Balance, oldOrder.MarginPrice);

			results.Add(CreateOrderResponse(newRegMsg, OrderStates.Failed, error: error));
			return;
		}

		state.OrderManager.RemoveOrder(oldOrder.TransactionId);
		state.OrderBook.RemoveQuote(oldOrder.TransactionId, oldOrder.Side, oldOrder.Price);

		results.Add(new ExecutionMessage
		{
			DataTypeEx = DataType.Transactions,
			SecurityId = replaceMsg.SecurityId,
			LocalTime = replaceMsg.LocalTime,
			ServerTime = serverTime,
			OriginalTransactionId = replaceMsg.OriginalTransactionId,
			PortfolioName = oldOrder.PortfolioName,
			OrderState = OrderStates.Done,
			Side = oldOrder.Side,
			Balance = oldOrder.Balance,
			OrderVolume = oldOrder.Volume,
			HasOrderInfo = true,
		});

		AddPortfolioUpdate(portfolio, replaceMsg.LocalTime, results);

		ProcessOrderRegister(newRegMsg, results);
	}

	private void ProcessOrderGroupCancel(OrderGroupCancelMessage groupMsg, List<Message> results)
	{
		var mode = groupMsg.Mode;

		if (mode.HasFlag(OrderGroupCancelModes.ClosePositions) && groupMsg.PortfolioName.IsEmpty())
		{
			results.Add(new ExecutionMessage
			{
				DataTypeEx = DataType.Transactions,
				OriginalTransactionId = groupMsg.TransactionId,
				OrderState = OrderStates.Failed,
				Error = new InvalidOperationException($"{nameof(OrderGroupCancelMessage)}: PortfolioName is required for ClosePositions mode"),
				LocalTime = groupMsg.LocalTime,
				ServerTime = groupMsg.LocalTime,
				HasOrderInfo = true,
			});
			return;
		}

		if (mode.HasFlag(OrderGroupCancelModes.CancelOrders))
		{
			foreach (var state in _securityStates.Values)
			{
				if (groupMsg.SecurityId != default && groupMsg.SecurityId != state.SecurityId)
					continue;

				var ordersToCancel = state.OrderManager
					.GetActiveOrders(groupMsg.PortfolioName, groupMsg.SecurityId == default ? null : groupMsg.SecurityId, groupMsg.Side)
					.ToList();

				foreach (var order in ordersToCancel)
				{
					var cancelMsg = new OrderCancelMessage
					{
						SecurityId = state.SecurityId,
						LocalTime = groupMsg.LocalTime,
						TransactionId = TransactionIdGenerator.GetNextId(),
						OriginalTransactionId = order.TransactionId,
						PortfolioName = order.PortfolioName,
					};

					ProcessOrderCancel(cancelMsg, results);
				}
			}
		}

		if (mode.HasFlag(OrderGroupCancelModes.ClosePositions))
		{
			foreach (var portfolio in _portfolioManager.GetAllPortfolios())
			{
				if (!groupMsg.PortfolioName.IsEmpty() &&
					!groupMsg.PortfolioName.Equals(portfolio.Name, StringComparison.OrdinalIgnoreCase))
					continue;

				foreach (var (securityId, volume, _) in portfolio.GetPositions())
				{
					if (groupMsg.SecurityId != default && groupMsg.SecurityId != securityId)
						continue;

					if (volume == 0)
						continue;

					if (groupMsg.Side.HasValue)
					{
						var positionSide = volume > 0 ? Sides.Buy : Sides.Sell;
						if (positionSide != groupMsg.Side.Value)
							continue;
					}

					var closeSide = volume > 0 ? Sides.Sell : Sides.Buy;
					var closeVolume = volume.Abs();

					var state = GetSecurityState(securityId);
					var bestPrice = closeSide == Sides.Buy
						? state.OrderBook.BestAsk?.price
						: state.OrderBook.BestBid?.price;

					if (!bestPrice.HasValue)
					{
						// Answered by silence the caller reads the close as carried out and its risk
						// as flat, while the position still stands.
						results.Add(new ExecutionMessage
						{
							DataTypeEx = DataType.Transactions,
							SecurityId = securityId,
							LocalTime = groupMsg.LocalTime,
							ServerTime = groupMsg.LocalTime,
							OriginalTransactionId = groupMsg.TransactionId,
							PortfolioName = portfolio.Name,
							OrderState = OrderStates.Failed,
							Error = new InvalidOperationException($"Position {volume} in {securityId} cannot be closed: the {closeSide.Invert()} side is empty."),
							HasOrderInfo = true,
						});
					}
					else
					{
						var closeMsg = new OrderRegisterMessage
						{
							SecurityId = securityId,
							LocalTime = groupMsg.LocalTime,
							// One request closes every position the account holds, and each close is an
							// order of its own: sharing the request's id would make two orders standing at
							// once indistinguishable, and fills keyed by it would book against a single one.
							TransactionId = TransactionIdGenerator.GetNextId(),
							Side = closeSide,
							Price = bestPrice.Value,
							Volume = closeVolume,
							OrderType = OrderTypes.Limit,
							PortfolioName = portfolio.Name,
						};

						var firstRow = results.Count;

						ProcessOrderRegister(closeMsg, results);
						NameAccountOn(results, firstRow, closeMsg);
					}
				}
			}
		}
	}

	/// <summary>
	/// States the account and the instrument on each transactional row from <paramref name="from"/>
	/// onwards that is missing them.
	/// </summary>
	/// <remarks>
	/// An order the engine materialised on its own behalf crossed no caller on its way in, so no
	/// map anywhere holds the account to put back on its rows afterwards - unattributed, they are
	/// booked against nobody.
	/// </remarks>
	private static void NameAccountOn(List<Message> results, int from, OrderRegisterMessage regMsg)
	{
		for (var i = from; i < results.Count; i++)
		{
			if (results[i] is not ExecutionMessage row)
				continue;

			if (row.PortfolioName.IsEmpty())
				row.PortfolioName = regMsg.PortfolioName;

			if (row.SecurityId == default)
				row.SecurityId = regMsg.SecurityId;
		}
	}

	private void ProcessOrderStatus(OrderStatusMessage statusMsg, List<Message> results)
	{
		results.Add(statusMsg.CreateResponse());

		if (!statusMsg.IsSubscribe)
			return;

		foreach (var state in _securityStates.Values)
		{
			var orders = statusMsg.PortfolioName.IsEmpty()
				? state.OrderManager.GetActiveOrders()
				: state.OrderManager.GetActiveOrders(statusMsg.PortfolioName);

			foreach (var order in orders)
			{
				// The number asked by is the one the venue issued, which comes from a different
				// generator than the transaction the caller issued.
				if (statusMsg.OrderId.HasValue && order.OrderId != statusMsg.OrderId.Value)
					continue;

				results.Add(new ExecutionMessage
				{
					DataTypeEx = DataType.Transactions,
					SecurityId = state.SecurityId,
					LocalTime = order.LocalTime,
					ServerTime = order.ServerTime,
					OriginalTransactionId = statusMsg.TransactionId,
					TransactionId = order.TransactionId,
					OrderId = order.OrderId,
					OrderState = OrderStates.Active,
					Balance = order.Balance,
					OrderVolume = order.Volume,
					OrderPrice = order.Price,
					Side = order.Side,
					PortfolioName = order.PortfolioName,
					OrderType = order.OrderType ?? OrderTypes.Limit,
					HasOrderInfo = true,
				});
			}
		}

		results.Add(statusMsg.CreateResult());
	}

	private void ProcessPortfolioLookup(PortfolioLookupMessage lookupMsg, List<Message> results)
	{
		results.Add(lookupMsg.CreateResponse());

		if (!lookupMsg.IsSubscribe)
			return;

		foreach (var portfolio in _portfolioManager.GetAllPortfolios())
		{
			if (!lookupMsg.PortfolioName.IsEmpty() &&
				!lookupMsg.PortfolioName.Equals(portfolio.Name, StringComparison.OrdinalIgnoreCase))
				continue;

			results.Add(new PortfolioMessage
			{
				PortfolioName = portfolio.Name,
				OriginalTransactionId = lookupMsg.TransactionId,
			});

			foreach (var (securityId, volume, _) in portfolio.GetPositions())
			{
				if (volume == 0)
					continue;

				results.Add(CreatePositionUpdate(portfolio, securityId, lookupMsg.LocalTime, lookupMsg.LocalTime));
			}
		}

		results.Add(lookupMsg.CreateResult());
	}

	private void ProcessPositionChange(PositionChangeMessage posMsg, List<Message> results)
	{
		var portfolio = GetPortfolio(posMsg.PortfolioName);

		if (posMsg.IsMoney())
		{
			var beginValue = (decimal?)posMsg.Changes.TryGetValue(PositionChangeTypes.BeginValue);
			if (beginValue.HasValue)
				portfolio.SetMoney(beginValue.Value);
		}
		else
		{
			var beginValue = (decimal?)posMsg.Changes.TryGetValue(PositionChangeTypes.BeginValue);
			if (beginValue.HasValue)
			{
				// Keep the average price the opening state was given. Without it the position
				// starts at 0 and the first close realizes the whole notional as profit.
				var avgPrice = (decimal?)posMsg.Changes.TryGetValue(PositionChangeTypes.AveragePrice);
				portfolio.SetPosition(posMsg.SecurityId, beginValue.Value, avgPrice ?? 0m);
			}

			var leverage = (decimal?)posMsg.Changes.TryGetValue(PositionChangeTypes.Leverage);
			if (leverage.HasValue)
			{
				var pos = portfolio.GetPosition(posMsg.SecurityId);
				if (pos is not null)
					pos.Leverage = leverage.Value;
			}
		}

		results.Add(posMsg.Clone());
	}

	/// <summary>
	/// Retire orders whose expiry has been reached and release the reservation held by their balance.
	/// </summary>
	/// <param name="time">Current engine time.</param>
	/// <param name="results">Where generated lifecycle and portfolio messages are added.</param>
	public void ProcessTime(DateTime time, List<Message> results)
	{
		foreach (var state in _securityStates.Values)
		{
			var expired = state.OrderManager.ProcessTime(time);
			foreach (var order in expired)
			{
				state.OrderBook.RemoveQuote(order.TransactionId, order.Side, order.Price);

				results.Add(new ExecutionMessage
				{
					DataTypeEx = DataType.Transactions,
					SecurityId = state.SecurityId,
					LocalTime = time,
					ServerTime = time,
					OriginalTransactionId = order.TransactionId,
					OrderId = order.OrderId,
					OrderState = OrderStates.Done,
					Side = order.Side,
					Balance = order.Balance,
					OrderVolume = order.Volume,
					PortfolioName = order.PortfolioName,
					HasOrderInfo = true,
				});

				// Nothing of the order is live any more, so what its balance held is the account's
				// again - no cancel can reach an order that is already gone.
				if (order.PortfolioName.IsEmpty())
					continue;

				var portfolio = GetPortfolio(order.PortfolioName);
				portfolio.ProcessOrderCancellation(state.SecurityId, order.Side, order.Balance, order.MarginPrice);
				AddPortfolioUpdate(portfolio, time, results);
			}
		}
	}

	/// <summary>
	/// The price the instrument last traded at, as far as this engine has been told.
	/// </summary>
	/// <param name="securityId">Instrument to read.</param>
	/// <returns>The price, or <see langword="null"/> when the venue has stated none.</returns>
	private decimal? TryGetLastTradePrice(SecurityId securityId)
		// Asking must not create a state for an instrument the engine has never seen.
		=> _securityStates.TryGetValue(securityId, out var state) ? state.LastTradePrice : null;

	/// <summary>
	/// The level a stop rests at when its activation price states a distance from the market rather
	/// than a price of its own: that far above the market for one that fires on a rise, that far
	/// below it for one that fires on a fall.
	/// </summary>
	/// <param name="marketPrice">Price the instrument is at.</param>
	/// <param name="percent">Distance from it, in percent.</param>
	/// <param name="side">Order side.</param>
	/// <param name="invertTrigger">Whether the stop fires on the opposite move, as a take-profit does.</param>
	/// <returns>The absolute level.</returns>
	private static decimal ResolveActivationPercent(decimal marketPrice, decimal percent, Sides side, bool invertTrigger)
	{
		// The same pairing of side and direction the trigger itself reads, so the level a stop is
		// armed at is on the side the price has to move to reach it.
		var firesOnRise = invertTrigger ? side == Sides.Sell : side == Sides.Buy;

		return marketPrice * (firesOnRise ? 1m + percent / 100m : 1m - percent / 100m);
	}

	/// <summary>
	/// Reads the stop the registration's condition describes, or <see langword="null"/> when it
	/// describes none and the order is an ordinary one.
	/// </summary>
	/// <param name="regMsg">Registration to read.</param>
	/// <param name="error">Why the condition describes a stop that cannot be placed, or
	/// <see langword="null"/> when it describes one that can, or none at all.</param>
	/// <returns>The stop to rest, or <see langword="null"/>.</returns>
	/// <remarks>
	/// A condition can carry both halves of a protective pair, so which half this order is, is told
	/// by the one that names an activation price: read as the other it would rest at 0, a level every
	/// price is already past, and fire on the first quote it sees. A take-profit rests exactly as a
	/// stop-loss does, and differs only in the direction the price has to move to reach it.
	/// </remarks>
	private StopOrderInfo CreateStopInfo(OrderRegisterMessage regMsg, out string error)
	{
		error = null;

		var stopCond = regMsg.Condition as IStopLossOrderCondition;
		var takeCond = regMsg.Condition as ITakeProfitOrderCondition;

		var isTake = stopCond?.ActivationPrice is null && takeCond?.ActivationPrice is not null;

		if (!isTake && stopCond is null)
			return null;

		var activationPrice = (isTake ? takeCond.ActivationPrice : stopCond.ActivationPrice) ?? 0;
		var percent = regMsg.Condition as IPercentStopOrderCondition;

		if (percent?.IsActivationPricePercent == true)
		{
			// The condition states a distance from the market, so the price the instrument is at is
			// snapshotted here and the stop rests at the absolute that distance resolves to. It is
			// taken from the price stops are measured against, which is the one the venue prints: an
			// instrument it has never printed states no such price, and the stop cannot be armed at
			// all - arming it at the raw number would put it at a level the first print is past.
			if (TryGetLastTradePrice(regMsg.SecurityId) is not decimal marketPrice)
			{
				error = $"Order {regMsg.TransactionId}: activation price is a percent of the market, and {regMsg.SecurityId} has no traded price to take it from.";
				return null;
			}

			activationPrice = ResolveActivationPercent(marketPrice, activationPrice, regMsg.Side, isTake);
		}

		return new()
		{
			TransactionId = regMsg.TransactionId,
			SecurityId = regMsg.SecurityId,
			Side = regMsg.Side,
			Volume = regMsg.Volume,
			PortfolioName = regMsg.PortfolioName,
			StopPrice = activationPrice,
			LimitPrice = isTake ? takeCond.ClosePositionPrice : stopCond.ClosePositionPrice,
			InvertTrigger = isTake,
			IsTrailing = !isTake && stopCond.IsTrailing,
			TrailingOffset = regMsg.Condition is StopOrderCondition soc ? soc.TrailingOffset : null,
			// A price stated as a percent stays a percent here; resolved to an absolute only when the
			// stop fires, against the level it fired at.
			IsLimitPricePercent = percent?.IsClosePositionPricePercent == true,
			IsTrailingOffsetPercent = percent?.IsTrailingOffsetPercent == true,
		};
	}

	private void RegisterStopOrder(OrderRegisterMessage regMsg, StopOrderInfo info, List<Message> results)
	{
		info.OrderId = OrderIdGenerator.GetNextId();
		info.Condition = regMsg.Condition.Clone();
		_stopOrderManager.Register(info);
		// A trailing order can be accepted before its first price establishes a watermark.
		var level = info.IsTrailing && info.BestSeenPrice is null ? (decimal?)null : info.StopPrice;
		results.Add(ReportStop(info, level, regMsg.LocalTime));
	}

	private static ExecutionMessage ReportStop(StopOrderInfo info, decimal? level, DateTime time)
	{
		// Reports are snapshots. A later move must not change the previous tick's stop.
		var condition = info.Condition.Clone();
		if (info.InvertTrigger)
			((ITakeProfitOrderCondition)condition).ActivationPrice = level;
		else
			((IStopLossOrderCondition)condition).ActivationPrice = level;

		if (condition is IPercentStopOrderCondition percent)
			percent.IsActivationPricePercent = false;

		return new()
		{
			DataTypeEx = DataType.Transactions,
			HasOrderInfo = true,
			SecurityId = info.SecurityId,
			LocalTime = time,
			ServerTime = time,
			OriginalTransactionId = info.TransactionId,
			OrderId = info.OrderId,
			OrderState = OrderStates.Active,
			OrderType = OrderTypes.Conditional,
			Condition = condition,
			PortfolioName = info.PortfolioName,
			Side = info.Side,
			OrderVolume = info.Volume,
			Balance = info.Volume,
		};
	}

	/// <summary>
	/// Check stop orders against a price and process triggered orders.
	/// </summary>
	public void CheckStopOrders(SecurityId securityId, decimal price, DateTime time, List<Message> results)
	{
		if (price == 0)
			throw ZeroPrice(securityId, nameof(price));

		// Every price a stop is measured against arrives here, so this is also where the instrument's
		// own price is kept: a distance stated as a percent of the market is then resolved from the
		// same stream that later reaches it.
		GetSecurityState(securityId).ProcessTradePrice(price);

		var triggers = _stopOrderManager.CheckPrice(securityId, price, time, out var moved);

		if (moved != null)
		{
			foreach (var (info, level) in moved)
				results.Add(ReportStop(info, level, time));
		}

		foreach (var trigger in triggers)
		{
			// The derived order carries the stop's own transaction id, so the rows it raises are the
			// stop's own lifecycle from here on.
			ProcessOrderRegister(trigger.ResultingOrder, results);
		}
	}

	private void Reset(List<Message> results)
	{
		_securityStates.Clear();
		_portfolioManager.Clear();
		_reportedUnrealizedPnL.Clear();
		_stopOrderManager.Clear();
		_lastInputTime = default;

		OrderIdGenerator.Current = Settings.InitialOrderId;
		TradeIdGenerator.Current = Settings.InitialTradeId;

		results.Add(new ResetMessage());
	}

	/// <summary>
	/// Check whether the registration is allowed: the instrument is trading, there is a market to
	/// price the order at, and the account can afford it.
	/// </summary>
	/// <param name="regMsg">Registration to check.</param>
	/// <param name="chargedPrice">Price the order will actually be charged at, or <see langword="null"/> when the book offers none.</param>
	/// <returns>The reason the registration must be refused, or <see langword="null"/> when it is allowed.</returns>
	public InvalidOperationException ValidateRegistration(OrderRegisterMessage regMsg, decimal? chargedPrice)
	{
		if (regMsg is null)
			throw new ArgumentNullException(nameof(regMsg));

		// A halted instrument takes no orders at all, whatever the account can pay for.
		if (Settings.CheckTradingState && GetSecurityState(regMsg.SecurityId).TradingState == SecurityStates.Stoped)
			return new InvalidOperationException(LocalizedStrings.SecurityStopped.Put(regMsg.SecurityId));

		// A market order names no price, so only the book can give it one: nothing quoted on the side
		// it takes from means there is no market for it to trade at, and whether the account could
		// pay for it never arises. Letting it through finishes it untraded and says nothing.
		if (chargedPrice is not decimal price)
			return new InvalidOperationException($"Order {regMsg.TransactionId}: no price to trade at, the {regMsg.Side.Invert()} side of the book is empty.");

		if (!Settings.CheckMoney)
			return null;

		return _portfolioManager.ValidateFunds(regMsg.PortfolioName, regMsg.SecurityId, price, regMsg.Volume);
	}

	/// <summary>
	/// Price the order will be charged at: its own price when it names one, the opposite best for a market order.
	/// </summary>
	private static decimal? GetChargedPrice(OrderRegisterMessage regMsg, SecurityState state)
	{
		if (regMsg.OrderType != OrderTypes.Market)
			return regMsg.Price;

		return regMsg.Side == Sides.Buy
			? state.OrderBook.BestAsk?.price
			: state.OrderBook.BestBid?.price;
	}

	/// <summary>
	/// The engine's own books, read as the price an open position could be closed at.
	/// </summary>
	private sealed class BookMarkPrices(MatchingEngineAdapter engine) : IMarkPrices
	{
		public decimal? TryGetClosePrice(SecurityId securityId, Sides closeSide)
		{
			// Asking must not create a state for an instrument the engine has never seen.
			if (!engine._securityStates.TryGetValue(securityId, out var state))
				return null;

			return state.TryGetClosePrice(closeSide);
		}
	}

	private EmulatedPortfolio GetPortfolio(string name)
	{
		return _portfolioManager.GetPortfolio(name);
	}

	private static void IncreaseDepthVolumeIfNeeded(OrderRegisterMessage regMsg, SecurityState state)
	{
		var oppositeSide = regMsg.Side.Invert();
		var oppositeBest = regMsg.Side == Sides.Buy
			? state.OrderBook.BestAsk
			: state.OrderBook.BestBid;

		if (!oppositeBest.HasValue)
			return;

		var bestOppPrice = oppositeBest.Value.price;

		// A market order names no price and crosses by definition, on either side.
		var canMatch = regMsg.OrderType == OrderTypes.Market || (regMsg.Side == Sides.Buy
			? regMsg.Price >= bestOppPrice
			: regMsg.Price <= bestOppPrice);

		var quotesVolume = regMsg.Side == Sides.Buy
			? state.OrderBook.TotalAskVolume
			: state.OrderBook.TotalBidVolume;

		if (!canMatch || quotesVolume > regMsg.Volume)
			return;

		var worstLevel = regMsg.Side == Sides.Buy
			? state.OrderBook.GetWorstAsk()
			: state.OrderBook.GetWorstBid();

		if (!worstLevel.HasValue)
			return;

		var leftVolume = (regMsg.Volume - quotesVolume) + 1;
		var lastVolume = worstLevel.Value.volume;
		var lastPrice = worstLevel.Value.price;
		var priceStep = state.PriceStep;

		while (leftVolume > 0)
		{
			var nextPrice = lastPrice + priceStep * (oppositeSide == Sides.Buy ? -1 : 1);

			// Every level the book gains has to be a price someone could really have traded at, so
			// the walk stops before it reaches zero rather than handing lots away for nothing.
			if (nextPrice <= 0)
				break;

			lastVolume *= 2;
			lastPrice = nextPrice;
			leftVolume -= lastVolume;
			state.OrderBook.UpdateLevel(oppositeSide, lastPrice, lastVolume);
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

	/// <summary>
	/// The money row stating what an account holds: its realized and unrealized result, what its
	/// working orders hold, and what it can trade with now.
	/// </summary>
	/// <param name="portfolio">The account the row is about.</param>
	/// <param name="time">Time to stamp the row with.</param>
	/// <returns>The row.</returns>
	public static PositionChangeMessage CreatePortfolioUpdate(EmulatedPortfolio portfolio, DateTime time)
	{
		if (portfolio is null)
			throw new ArgumentNullException(nameof(portfolio));

		var unrealizedPnL = portfolio.UnrealizedPnL;
		var totalPnL = portfolio.RealizedPnL - portfolio.Commission + unrealizedPnL;

		return new PositionChangeMessage
		{
			SecurityId = SecurityId.Money,
			ServerTime = time,
			LocalTime = time,
			PortfolioName = portfolio.Name,
		}
		.Add(PositionChangeTypes.RealizedPnL, portfolio.RealizedPnL)
		.TryAdd(PositionChangeTypes.UnrealizedPnL, unrealizedPnL, true)
		.Add(PositionChangeTypes.VariationMargin, totalPnL)
		.Add(PositionChangeTypes.CurrentValue, portfolio.CurrentMoney)
		.Add(PositionChangeTypes.BlockedValue, portfolio.BlockedMoney)
		.Add(PositionChangeTypes.Commission, portfolio.Commission);
	}

	private static void AddPortfolioUpdate(EmulatedPortfolio portfolio, DateTime time, List<Message> results)
		=> results.Add(CreatePortfolioUpdate(portfolio, time));

	/// <summary>
	/// Create the message that reports one position of an account: its size, entry price and floating profit.
	/// </summary>
	/// <param name="portfolio">The account.</param>
	/// <param name="securityId">Security ID.</param>
	/// <param name="serverTime">Server time.</param>
	/// <param name="localTime">Local time.</param>
	/// <returns>The position update.</returns>
	public PositionChangeMessage CreatePositionUpdate(EmulatedPortfolio portfolio, SecurityId securityId, DateTime serverTime, DateTime localTime)
	{
		if (portfolio is null)
			throw new ArgumentNullException(nameof(portfolio));

		var position = portfolio.GetPosition(securityId);

		return CreatePositionUpdate(portfolio, securityId, position, position is null ? 0m : portfolio.GetUnrealizedPnL(position), serverTime, localTime);
	}

	private PositionChangeMessage CreatePositionUpdate(EmulatedPortfolio portfolio, SecurityId securityId, PositionInfo position, decimal? unrealizedPnL, DateTime serverTime, DateTime localTime)
	{
		if (position is not null && unrealizedPnL is decimal reported)
			_reportedUnrealizedPnL[position] = reported;

		return new PositionChangeMessage
		{
			SecurityId = securityId,
			ServerTime = serverTime,
			LocalTime = localTime,
			PortfolioName = portfolio.Name,
		}
		.Add(PositionChangeTypes.CurrentValue, position?.CurrentValue ?? 0m)
		.TryAdd(PositionChangeTypes.AveragePrice, position?.AveragePrice)
		.TryAdd(PositionChangeTypes.UnrealizedPnL, unrealizedPnL, true);
	}

	/// <summary>
	/// Report again every open position whose floating profit the market has moved since it was last reported.
	/// </summary>
	/// <param name="time">Time of the move.</param>
	/// <param name="results">Messages to add the reports to.</param>
	public void AddPositionRevaluations(DateTime time, List<Message> results)
	{
		if (results is null)
			throw new ArgumentNullException(nameof(results));

		foreach (var portfolio in _portfolioManager.GetAllPortfolios())
		{
			foreach (var position in portfolio.GetAllPositions())
			{
				if (position.CurrentValue == 0 || portfolio.GetUnrealizedPnL(position) is not decimal unrealizedPnL)
					continue;

				if (_reportedUnrealizedPnL.TryGetValue(position, out var reported) && reported == unrealizedPnL)
					continue;

				results.Add(CreatePositionUpdate(portfolio, position.SecurityId, position, unrealizedPnL, time, time));
			}
		}
	}

	/// <summary>
	/// Send out message.
	/// </summary>
	public ValueTask SendOutMessageAsync(Message message, CancellationToken cancellationToken)
		=> NewOutMessageAsync.InvokeAsync(message, cancellationToken);
}
