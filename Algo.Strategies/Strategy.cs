namespace StockSharp.Algo.Strategies;

using StockSharp.Algo.PnL;
using StockSharp.Algo.Risk;
using StockSharp.Algo.Statistics;
using StockSharp.Algo.Strategies.Protective;
using StockSharp.Algo.Testing;

/// <summary>
/// The base class for all trade strategies.
/// </summary>
public partial class Strategy : BaseLogReceiver, IStrategyHost, IPositionProvider, INotifyPropertyChangedEx, ITimeProvider, IStrategy, ICustomTypeDescriptor, IScheduledTask
{
	private IConnector _connector;
	private readonly StrategyPositionManager _posManager;
	private readonly HashSet<Order> _pendingOwnOrders = [];
	private readonly HashSet<long> _ordersAdjustedByTrade = [];

	// The subscriptions that got going, and those refused before they did: a refused one never comes online and does not keep
	// the strategy offline, while one that fails after it got going takes the data the strategy relies on with it.
	private readonly SynchronizedSet<Subscription> _startedSubscriptions = [];
	private readonly SynchronizedSet<Subscription> _refusedSubscriptions = [];

	private readonly Action<MyTrade> _beforeTradeProcessing;
	private readonly Dictionary<(SecurityId secId, string pfName), decimal> _positions = [];
	private string _idStr;
	private Subscription _portfolioLookup;
	private DateTime _firstOrderTime;
	private DateTime _lastOrderTime;
	private TimeSpan _maxOrdersKeepTime = TimeSpan.FromTicks((long)(TimeSpan.TicksPerDay * 1.5));
	private bool _isTradingBlocked;
	// Set the moment a stop is requested (before the Stopping state round-trips through the engine) so
	// CanTrade rejects new orders immediately. Cleared on start/reset.
	private bool _stopping;
	// Set by RequestStop. The stop itself is carried out by OnNewMessage, which can wait for it.
	private volatile bool _isStopRequested;
	private bool _isOnline;
	private decimal _position;
	private LogLevels _errorState;
	private string _lastCantTradeReason;
	private DateTime _startedTime;
	private TimeSpan _totalWorkingTime;
	private Action<TimeSpan> _currentTimeChanged;
	private bool _isProcessingConnectorMessage;
	private IRandomProvider _randomProvider = DefaultRandomProvider.Instance;

	private Unit _takeProfit, _stopLoss;
	private bool _isStopTrailing;
	private TimeSpan _takeTimeout, _stopTimeout;
	private bool _protectiveUseMarketOrders;
	private bool _isLocalStop;
	private ProtectiveController _protectiveController;
	private readonly SynchronizedDictionary<IProtectivePositionController, (Security security, Portfolio portfolio, Order exit)> _protectedPositions = [];

	/// <summary>
	/// Initializes a new instance <see cref="Strategy"/>.
	/// </summary>
	public Strategy()
		: this(new PnLManager { UseOrderBook = true }, new StatisticManager())
	{
	}

	/// <summary>
	/// Initializes a new instance <see cref="Strategy"/>.
	/// </summary>
	/// <param name="pnlManager">PnL manager.</param>
	/// <param name="stats">Statistic manager.</param>
	public Strategy(IPnLManager pnlManager, IStatisticManager stats)
	{
		PnLManager = pnlManager ?? throw new ArgumentNullException(nameof(pnlManager));
		StatisticManager = stats ?? throw new ArgumentNullException(nameof(stats));

		_posManager = new(EnsureGetId);
		_posManager.PositionProcessed += ProcessStrategyPosition;

		Engine = new(this, PnLManager, OnEngineStateChangedAsync);
		OrderProcessor = new(StatisticManager);
		Trades = new(PnLManager, StatisticManager, FeedSecurityToPnL);
		_beforeTradeProcessing = ProcessTrackedTrade;
		Positions = new(StatisticManager);
		Subscriptions = new(this);
		RiskManager = new RiskManager();

		Parameters = new(this);

		InitParameters();

		// Wire the indicator collection's default-source inheritance.
		InitIndicators();

		NameGenerator = new(this);
		// Apply generated names through the base setter so auto-generation is not disabled by our own update.
		NameGenerator.Changed += name => base.Name = name;
		// Seed the default short name (e.g. "SS" for SmaStrategy); the generator refines it as Security/Portfolio
		// are assigned. The generator's initial Changed fires before the handler above is attached, so set it here.
		base.Name = NameGenerator.ShortName;

		Subscriptions.SubscriptionRequested += s => _connector?.Subscribe(s);
		Subscriptions.UnsubscriptionRequested += s => _connector?.UnSubscribe(s);

		Engine.CanFinalStop = CanFinalStop;

		Engine.CurrentPriceUpdated += (secId, price, serverTime, localTime) =>
		{
			_posManager.UpdateCurrentPrice(secId, price, serverTime, localTime);
			OnCurrentPriceUpdated(secId, price, serverTime, localTime);

			if (!_isProcessingConnectorMessage)
				TryActivateProtection(secId, price, serverTime, requireStarted: false);
		};
		OrderProcessor.Registered += OnOrderRegistered;
#pragma warning disable CS0618 // the OrderRegistered event is obsolete but still part of the strategy surface.
		OrderProcessor.Registered += o => OrderRegistered?.Invoke(o);
#pragma warning restore CS0618
		OrderProcessor.Registered += order =>
		{
			// Conditional (stop/take) orders never fold their commission into the strategy total
			// (see OrderPipeline.ProcessOrder), so do not raise the commission-changed notification for
			// them either. Latency is applied for both kinds.
			if (order.Type != OrderTypes.Conditional && order.Commission is not null)
				RaiseCommissionChanged();

			ChangeLatency(order.LatencyRegistration);
		};
		OrderProcessor.Registered += TrackOrderLifetime;
		OrderProcessor.Registered += order =>
		{
			// An order can be confirmed after the strategy has already entered the Stopping state (the
			// initial CancelAllActiveOrders sweep ran before it was acknowledged). Re-cancel such a freshly
			// confirmed, cancelable order exactly once.
			if (ProcessState == ProcessStates.Stopping && CancelOrdersWhenStopping
				&& !order.State.IsFinal() && OrderProcessor.TryMarkCanceled(order))
			{
				// Go straight to the connector: the public CancelOrder would be blocked by its Stopping-state guard.
				CancelOrderHandler(order);
			}
		};
		OrderProcessor.Changed += HandleOrderChanged;
		Trades.PnLChanged += ObservePnL;
		Trades.CommissionChanged += RaiseCommissionChanged;
		Trades.SlippageChanged += RaiseSlippageChanged;
		Trades.TradeAdded += trade =>
		{
			trade.Position = GetPositionValue(trade.Order.Security, trade.Order.Portfolio);

			if (_protectiveController is not null)
			{
				var security = trade.Order.Security;
				var portfolio = trade.Order.Portfolio;
				var securityId = security.ToSecurityId();
				var posController = _protectiveController.GetController(
					securityId,
					portfolio.Name,
					GetProtectiveBehaviourFactory(security, portfolio),
					_takeProfit ?? new(), _stopLoss ?? new(), _isStopTrailing, _takeTimeout, _stopTimeout, _protectiveUseMarketOrders);

				var info = posController.Update(trade.Trade.Price, trade.GetPosition(), trade.Trade.ServerTime);

				if (posController.Position == 0)
					_protectedPositions.Remove(posController);
				else if (info is not null)
					ActiveProtection(posController, security, portfolio, info.Value);
				else
					_protectedPositions.TryAdd(posController, (security, portfolio, null));
			}
		};
		// A fill callback may enter another position synchronously. Finish updating protection first.
		Trades.TradeAdded += OnOwnTradeReceived;
#pragma warning disable CS0618 // the NewMyTrade event is obsolete but still part of the strategy surface.
		Trades.TradeAdded += t => NewMyTrade?.Invoke(t);
#pragma warning restore CS0618
		Positions.NewPosition += OnNewPosition;
		Positions.PositionChanged += OnPositionChanged;
		Engine.PnLRefreshRequired += time =>
		{
			if (((IStrategyHost)this).HasPositions)
				ObservePnL(time);
		};
	}

	/// <summary>
	/// State machine + message routing.
	/// </summary>
	[Browsable(false)]
	public StrategyEngine Engine { get; }

	/// <summary>
	/// Order tracking and processing pipeline.
	/// </summary>
	[Browsable(false)]
	public OrderPipeline OrderProcessor { get; }

	/// <summary>
	/// Strategy orders.
	/// </summary>
	[Browsable(false)]
	public IEnumerable<Order> Orders => OrderProcessor.Orders;

	/// <summary>
	/// Trade processing and PnL.
	/// </summary>
	[Browsable(false)]
	public TradePipeline Trades { get; }

	/// <summary>
	/// Position event handling.
	/// </summary>
	[Browsable(false)]
	public PositionPipeline Positions { get; }

	/// <summary>
	/// Subscription management.
	/// </summary>
	[Browsable(false)]
	public SubscriptionRegistry Subscriptions { get; }

	private IPnLManager _pnLManager;
	private IStatisticManager _statisticManager;

	/// <summary>
	/// PnL manager.
	/// </summary>
	[Browsable(false)]
	public IPnLManager PnLManager
	{
		get => _pnLManager;
		set
		{
			// A null manager is rejected. The engine and the trade pipeline capture the manager by reference,
			// so re-point them when it is swapped; both are null only during the constructor's first assignment.
			_pnLManager = value ?? throw new ArgumentNullException(nameof(value));

			Engine?.SetPnLManager(_pnLManager);
			Trades?.SetPnLManager(_pnLManager);
		}
	}

	/// <summary>
	/// Statistics manager.
	/// </summary>
	[Browsable(false)]
	public IStatisticManager StatisticManager
	{
		get => _statisticManager;
		protected set
		{
			// A null manager is rejected. Re-point the pipelines that capture the statistic manager by
			// reference (they are null only during the constructor's first assignment).
			_statisticManager = value ?? throw new ArgumentNullException(nameof(value));

			OrderProcessor?.SetStatisticManager(_statisticManager);
			Trades?.SetStatisticManager(_statisticManager);
			Positions?.SetStatisticManager(_statisticManager);
		}
	}

	private IRiskManager _riskManager;

	/// <summary>
	/// Risk manager.
	/// </summary>
	[Browsable(false)]
	public IRiskManager RiskManager
	{
		get => _riskManager;
		set
		{
			// A null manager is rejected. The strategy is adopted as the rule parent (only when the manager
			// has none) so error-count / position risk rules resolve correctly.
			_riskManager = value ?? throw new ArgumentNullException(nameof(value));
			_riskManager.Parent ??= this;
		}
	}

	/// <summary>
	/// Connector (via interface for testability).
	/// </summary>
	[Browsable(false)]
	public virtual IConnector Connector
	{
		get => _connector;
		set
		{
			if (_connector == value)
				return;

			if (_connector != null)
				UnsubscribeConnector();

			_connector = value;

			if (_connector != null)
				SubscribeConnector();

			ConnectorChanged?.Invoke();
		}
	}

	/// <inheritdoc />
	public void RaiseParametersChanged([CallerMemberName]string name = default)
	{
		ParametersChanged?.Invoke();
		this.Notify(name);
	}

	/// <summary>
	/// Current position (primary security).
	/// </summary>
	[Browsable(false)]
	public decimal Position
	{
		get => Security == null || Portfolio == null ? _position : GetPositionValue(Security, Portfolio) ?? _position;
		set
		{
			_position = value;

			if (Security != null)
			{
				var key = (Security.ToSecurityId(), Portfolio?.Name ?? string.Empty);
				_positions[key] = value;

				if (Portfolio != null)
					_posManager.SetPosition(Security, Portfolio, value, ((IStrategyHost)this).CurrentTime);
			}
		}
	}

	/// <summary>
	/// Get position value for specific security and portfolio.
	/// </summary>
	public decimal? GetPositionValue(Security sec, Portfolio pf)
	{
		return _posManager.TryGetPosition(sec, pf)?.CurrentValue;
	}

	/// <summary>
	/// All tracked positions.
	/// </summary>
	[Browsable(false)]
	public IReadOnlyDictionary<(SecurityId secId, string pfName), decimal> PositionsList => _positions;

	/// <summary>
	/// Latency.
	/// </summary>
	[Browsable(false)]
	public TimeSpan? Latency { get; set; }

	/// <summary>
	/// Where anything in the strategy that draws at random takes its draws from.
	/// </summary>
	/// <remarks>
	/// One source for the whole strategy, so a run that depends on a draw can be repeated:
	/// set a seeded source and the same backtest produces the same result, set a stub and a
	/// test states what the draws will be. Never null - left alone it is the shared unseeded
	/// source, and the strategy varies from run to run as it always did.
	/// </remarks>
	[Browsable(false)]
	public IRandomProvider RandomProvider
	{
		get => _randomProvider;
		set => _randomProvider = value ?? throw new ArgumentNullException(nameof(value));
	}

	/// <summary>
	/// Error state.
	/// </summary>
	[Browsable(false)]
	public LogLevels ErrorState
	{
		get => _errorState;
		set
		{
			if (_errorState == value)
				return;

			_errorState = value;
			this.Notify();
		}
	}

	/// <inheritdoc />
	protected override void RaiseLog(LogMessage message)
	{
		if (message is null)
			throw new ArgumentNullException(nameof(message));

		// Promote ErrorState from logging: a warning raises Info -> Warning, an error escalates straight
		// to Error.
		switch (message.Level)
		{
			case LogLevels.Warning:
				if (ErrorState == LogLevels.Info)
					ErrorState = LogLevels.Warning;
				break;
			case LogLevels.Error:
				ErrorState = LogLevels.Error;
				break;
		}

		base.RaiseLog(message);
	}

	/// <summary>
	/// Strategy start time.
	/// </summary>
	[Browsable(false)]
	public DateTime StartedTime
	{
		get => _startedTime;
		private set
		{
			if (_startedTime == value)
				return;

			_startedTime = value;
			this.Notify();
		}
	}

	/// <summary>
	/// Total working time.
	/// </summary>
	[Browsable(false)]
	public TimeSpan TotalWorkingTime
	{
		get => _totalWorkingTime;
		private set
		{
			if (_totalWorkingTime == value)
				return;

			_totalWorkingTime = value;
			this.Notify();
		}
	}

	/// <summary>
	/// Whether the strategy is formed.
	/// </summary>
	/// <remarks>
	/// Default implementation uses the <see cref="Indicators"/> collection to check that every tracked
	/// indicator is formed. An empty collection is considered formed.
	/// </remarks>
	[Browsable(false)]
	public virtual bool IsFormed => _indicators.All(i => i.IsFormed);

	/// <summary>
	/// Is online.
	/// </summary>
	[Browsable(false)]
	public bool IsOnline
	{
		get => _isOnline;
		private set
		{
			if (_isOnline == value)
				return;

			_isOnline = value;
			this.Notify();
			IsOnlineChanged?.Invoke(this);
		}
	}

	/// <summary>
	/// Total accumulated commission (from orders + trades).
	/// </summary>
	[Browsable(false)]
	public decimal? Commission =>
		OrderProcessor.Commission is null && Trades.Commission is null
			? null : (OrderProcessor.Commission ?? 0m) + (Trades.Commission ?? 0m);

	/// <summary>
	/// Total accumulated slippage.
	/// </summary>
	[Browsable(false)]
	public decimal? Slippage => Trades.Slippage;

	/// <summary>
	/// Error event.
	/// </summary>
	public event Action<IStrategy, Exception> Error;

	/// <summary>
	/// Connector changed event.
	/// </summary>
	public event Action ConnectorChanged;

	/// <summary>
	/// Strategy parameters changed event.
	/// </summary>
	public event Action ParametersChanged;

	/// <summary>
	/// <see cref="ProcessState"/> change event.
	/// </summary>
	public event Action<IStrategy> ProcessStateChanged;

	/// <summary>
	/// The event of order successful registration.
	/// </summary>
	[Obsolete("Use OrderReceived event.")]
	public event Action<Order> OrderRegistered;

	/// <summary>
	/// The event of order change.
	/// </summary>
	[Obsolete("Use OrderReceived event.")]
	public event Action<Order> OrderChanged;

	/// <summary>
	/// The event of new own trade occurring.
	/// </summary>
	[Obsolete("Use OwnTradeReceived event.")]
	public event Action<MyTrade> NewMyTrade;

	/// <summary>
	/// Strategy parameters.
	/// </summary>
	[Browsable(false)]
	public StrategyParameterDictionary Parameters { get; }

	private StrategyParam<T> Param<T>(StrategyParam<T> p)
	{
		Parameters.Add(p ?? throw new ArgumentNullException(nameof(p)));
		return p;
	}

	/// <summary>
	/// Create and register a strategy parameter.
	/// </summary>
	/// <typeparam name="T">The type of the parameter value.</typeparam>
	/// <param name="id">Parameter identifier.</param>
	/// <param name="initialValue">The initial value.</param>
	/// <returns>The strategy parameter.</returns>
	public StrategyParam<T> Param<T>(string id, T initialValue = default)
		=> Param(new StrategyParam<T>(id, initialValue)).SetBasic(true);

	/// <summary>
	/// Realized and unrealized profit and loss before commission.
	/// </summary>
	[Browsable(false)]
	public decimal PnL => PnLManager.GetPnL();

	/// <summary>
	/// Change in equity after commission, including open positions.
	/// </summary>
	[Browsable(false)]
	public decimal NetPnL => TraderHelper.GetNetPnL(PnL, Commission);

	/// <summary>
	/// The last error that occurred in the strategy.
	/// </summary>
	[Browsable(false)]
	public Exception LastError { get; private set; }

	/// <summary>
	/// Strategy reset event.
	/// </summary>
	public event Action Reseted;

	/// <inheritdoc />
	public event PropertyChangedEventHandler PropertyChanged;

	/// <summary>
	/// Commission changed event.
	/// </summary>
	public event Action CommissionChanged;

	/// <summary>
	/// Slippage changed event.
	/// </summary>
	public event Action SlippageChanged;

	/// <summary>
	/// Latency changed event.
	/// </summary>
	public event Action LatencyChanged;

	/// <summary>
	/// PnL changed event.
	/// </summary>
	public event Action PnLChanged;

	/// <summary>
	/// PnL received event.
	/// </summary>
	[Obsolete("Use PnLReceived2 event.")]
	public event Action<Subscription> PnLReceived;

	/// <summary>
	/// PnL received event.
	/// </summary>
	public event Action<Subscription, Portfolio, DateTime, decimal, decimal?, decimal?> PnLReceived2;

	/// <summary>
	/// Order is about to be registered.
	/// </summary>
	public event Action<Order> OrderRegistering;

	/// <summary>
	/// Order is about to be re-registered.
	/// </summary>
	public event Action<Order, Order> OrderReRegistering;

	/// <summary>
	/// Order is about to be canceled.
	/// </summary>
	public event Action<Order> OrderCanceling;

	/// <summary>
	/// Order registration failed.
	/// </summary>
	[Obsolete("Use OrderRegisterFailReceived event.")]
	public event Action<OrderFail> OrderRegisterFailed;

	/// <summary>
	/// Order edited.
	/// </summary>
	[Obsolete("Use OrderReceived event.")]
	public event Action<long, Order> OrderEdited;

	/// <summary>
	/// Order edit failed.
	/// </summary>
	[Obsolete("Use OrderEditFailReceived event.")]
	public event Action<long, OrderFail> OrderEditFailed;

	/// <summary>
	/// Order cancellation failed.
	/// </summary>
	[Obsolete("Use OrderCancelFailReceived event.")]
	public event Action<OrderFail> OrderCancelFailed;

	/// <summary>
	/// Order registration failure.
	/// </summary>
	public event Action<Subscription, OrderFail> OrderRegisterFailReceived;

	/// <summary>
	/// Order cancel failure.
	/// </summary>
	public event Action<Subscription, OrderFail> OrderCancelFailReceived;

	/// <summary>
	/// Order edit failure.
	/// </summary>
	public event Action<Subscription, OrderFail> OrderEditFailReceived;

	/// <summary>
	/// Subscription is started.
	/// </summary>
	public event Action<Subscription> SubscriptionStarted;

	/// <summary>
	/// Subscription is online.
	/// </summary>
	public event Action<Subscription> SubscriptionOnline;

	/// <summary>
	/// Subscription is stopped.
	/// </summary>
	public event Action<Subscription, Exception> SubscriptionStopped;

	/// <summary>
	/// Subscription failed.
	/// </summary>
	public event Action<Subscription, Exception, bool> SubscriptionFailed;

	/// <summary>
	/// Subscription value received.
	/// </summary>
	public event Action<Subscription, object> SubscriptionReceived;

	/// <summary>
	/// Level1 value received.
	/// </summary>
	public event Action<Subscription, Level1ChangeMessage> Level1Received;

	/// <summary>
	/// Order book value received.
	/// </summary>
	public event Action<Subscription, IOrderBookMessage> OrderBookReceived;

	/// <summary>
	/// Tick trade value received.
	/// </summary>
	public event Action<Subscription, ITickTradeMessage> TickTradeReceived;

	/// <summary>
	/// Order log value received.
	/// </summary>
	public event Action<Subscription, IOrderLogMessage> OrderLogReceived;

	/// <summary>
	/// Security value received.
	/// </summary>
	public event Action<Subscription, Security> SecurityReceived;

	/// <summary>
	/// Board value received.
	/// </summary>
	public event Action<Subscription, ExchangeBoard> BoardReceived;

	/// <summary>
	/// News value received.
	/// </summary>
	public event Action<Subscription, News> NewsReceived;

	/// <summary>
	/// Candle value received.
	/// </summary>
	public event Action<Subscription, ICandleMessage> CandleReceived;

	/// <summary>
	/// Own trade value received.
	/// </summary>
	public event Action<Subscription, MyTrade> OwnTradeReceived;

	/// <summary>
	/// An order belonging to this strategy was received or updated.
	/// </summary>
	public event Action<Subscription, Order> OrderReceived;

	/// <summary>
	/// Portfolio value received.
	/// </summary>
	public event Action<Subscription, Portfolio> PortfolioReceived;

	/// <summary>
	/// Position value received.
	/// </summary>
	public event Action<Subscription, Position> PositionReceived;

	/// <summary>
	/// Data type value received.
	/// </summary>
	public event Action<Subscription, DataType> DataTypeReceived;

	/// <summary>
	/// Online state changed.
	/// </summary>
	public event Action<Strategy> IsOnlineChanged;

	/// <summary>
	/// Position changed.
	/// </summary>
	[Obsolete("Use IPositionProvider.PositionChanged instead.")]
	public event Action PositionChanged;

	private Action<Position> _newPosition;
	private Action<Position> _positionChanged;

	/// <summary>
	/// Current process state.
	/// </summary>
	[Browsable(false)]
	public ProcessStates ProcessState => Engine.ProcessState;

	/// <summary>
	/// Start the strategy.
	/// </summary>
	public ValueTask StartAsync(CancellationToken cancellationToken = default)
	{
		// Clear the stop request so CanTrade allows orders again on (re)start.
		_stopping = false;
		_maxOrdersKeepTime = TimeSpan.FromTicks((long)(OrdersKeepTime.Ticks * 1.5));
		return Engine.RequestStartAsync(cancellationToken);
	}

	/// <summary>
	/// Start the strategy.
	/// </summary>
	[Obsolete("Use StartAsync instead.")]
	public void Start() => AsyncHelper.Run(() => StartAsync());

	/// <summary>
	/// Stop the strategy.
	/// </summary>
	public ValueTask StopAsync(CancellationToken cancellationToken = default)
	{
		// Flag the stop request before the Stopping state round-trips through the engine, so CanTrade
		// rejects new orders immediately. Skip the no-op already-stopped case.
		if (ProcessState != ProcessStates.Stopped)
			_stopping = true;

		return Engine.RequestStopAsync(cancellationToken);
	}

	/// <summary>
	/// Stop the strategy with error.
	/// </summary>
	/// <param name="error">The error that caused the stop.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	public ValueTask StopAsync(Exception error, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(error);

		OnError(error);
		return StopAsync(cancellationToken);
	}

	/// <summary>
	/// Ask the strategy to stop from code that cannot wait for <see cref="StopAsync(CancellationToken)"/>,
	/// such as a handler of market data. New orders are refused from this call on; the strategy is stopped
	/// when it handles the next message of the connector.
	/// </summary>
	protected void RequestStop()
	{
		if (ProcessState == ProcessStates.Stopped)
			return;

		_stopping = true;
		_isStopRequested = true;
	}

	/// <summary>
	/// Ask the strategy to stop because of the error, from code that cannot wait for
	/// <see cref="StopAsync(Exception, CancellationToken)"/>. The error is reported at once.
	/// </summary>
	/// <param name="error">The error that caused the stop.</param>
	protected void RequestStop(Exception error)
	{
		ArgumentNullException.ThrowIfNull(error);

		OnError(error);
		RequestStop();
	}

	/// <summary>
	/// Stop the strategy.
	/// </summary>
	[Obsolete("Use StopAsync instead.")]
	public void Stop() => AsyncHelper.Run(() => StopAsync());

	/// <summary>
	/// Register an order via the connector.
	/// </summary>
	public void RegisterOrder(Order order)
	{
		if (order is null)
			throw new ArgumentNullException(nameof(order));

		PrepareNewOrder(order);

		if (RiskManager.Rules.Count > 0)
		{
			var action = ProcessRisk(order.CreateRegisterMessage());

			if (action is not null)
			{
				// A risk rule fired: veto the triggering order, it must not reach the connector.
				ProcessOrderFail(order, new InvalidOperationException(action.Value.GetFieldDisplayName()));
				return;
			}
		}

		if (!CanTrade(order.Security ?? Security, order.Portfolio ?? Portfolio, order.Side, order.Volume, out var reason))
		{
			ProcessOrderFail(order, new InvalidOperationException(reason));
			return;
		}

		OrderProcessor.TryAttach(order);
		OnOrderRegistering(order);
		SubmitNewOrder(order, () => _connector.RegisterOrder(order));
	}

	/// <summary>
	/// Cancel an order via the connector.
	/// </summary>
	public void CancelOrder(Order order)
	{
		if (ProcessState != ProcessStates.Started)
		{
			LogWarning(LocalizedStrings.StrategyInStateCannotCancelOrder, ProcessState);
			return;
		}

		if (order is null)
			throw new ArgumentNullException(nameof(order));

		if (TradingMode == StrategyTradingModes.Disabled)
		{
			LogWarning(LocalizedStrings.TradingDisabled);
			return;
		}

		if (!OrderProcessor.IsTracked(order))
			throw new ArgumentException(LocalizedStrings.OrderNotFromStrategy.Put(order.TransactionId, Name));

		if (!OrderProcessor.TryMarkCanceled(order))
		{
			LogWarning(LocalizedStrings.OrderAlreadySentCancel, order.TransactionId);
			return;
		}

		CancelOrderHandler(order);
	}

	/// <summary>
	/// Dispatch a cancel without the public guards (stop-time teardown); the caller handles the IsCanceled dedup.
	/// </summary>
	private void CancelOrderHandler(Order order)
	{
		if (order is null)
			throw new ArgumentNullException(nameof(order));

		try
		{
			OrderCanceling?.Invoke(order);
			_connector.CancelOrder(order);
		}
		catch (Exception error) when (ProcessState == ProcessStates.Stopping)
		{
			// A synchronous rejection has no later connector reply to release the stop.
			var fail = new OrderFail { Order = order, Error = error, ServerTime = CurrentTime, TransactionId = order.TransactionId };
			OnOrderCancelFailReceived(OrderLookup, fail);
			OnConnectorOrderCancelFailed(fail);
		}
	}

	/// <summary>
	/// Edit an order via the connector.
	/// </summary>
	/// <param name="order">Original order.</param>
	/// <param name="changes">Order changes.</param>
	public void EditOrder(Order order, Order changes)
	{
		if (order is null)
			throw new ArgumentNullException(nameof(order));

		if (changes is null)
			throw new ArgumentNullException(nameof(changes));

		if (!OrderProcessor.IsTracked(order))
			throw new ArgumentException(LocalizedStrings.OrderNotFromStrategy.Put(order.TransactionId, Name), nameof(order));

		if (!CanTrade(order.Security ?? Security, order.Portfolio ?? Portfolio, order.Side, changes.Volume, out var reason))
		{
			ProcessOrderFail(order, new InvalidOperationException(reason));
			return;
		}

		if (RiskManager.Rules.Count > 0)
		{
			// Skip the edit when a risk rule fires on the resulting register message.
			if (ProcessRisk(changes.CreateRegisterMessage()) is not null)
				return;
		}

		_connector.EditOrder(order, changes);
	}

	/// <summary>
	/// Re-register (cancel + register new) an order via the connector.
	/// </summary>
	/// <param name="oldOrder">Order to cancel.</param>
	/// <param name="newOrder">New order to register.</param>
	public void ReRegisterOrder(Order oldOrder, Order newOrder)
	{
		if (oldOrder is null)
			throw new ArgumentNullException(nameof(oldOrder));

		if (newOrder is null)
			throw new ArgumentNullException(nameof(newOrder));

		if (!OrderProcessor.IsTracked(oldOrder))
			throw new ArgumentException(LocalizedStrings.OrderNotFromStrategy.Put(oldOrder.TransactionId, Name), nameof(oldOrder));

		if (!CanTrade(newOrder.Security ?? Security, newOrder.Portfolio ?? Portfolio, newOrder.Side, newOrder.Volume, out var reason))
		{
			ProcessOrderFail(newOrder, new InvalidOperationException(reason));
			return;
		}

		PrepareNewOrder(newOrder);

		if (RiskManager.Rules.Count > 0)
		{
			var action = ProcessRisk(newOrder.CreateRegisterMessage());

			if (action is not null)
			{
				// A risk rule fired: veto the new order, it must not reach the connector.
				ProcessOrderFail(newOrder, new InvalidOperationException(action.Value.GetFieldDisplayName()));
				return;
			}
		}

		OrderProcessor.TryAttach(newOrder);
		OnOrderReRegistering(oldOrder, newOrder);
		SubmitNewOrder(newOrder, () => _connector.ReRegisterOrder(oldOrder, newOrder));
	}

	/// <summary>
	/// Create an initialized order object.
	/// </summary>
	/// <param name="side">Order side.</param>
	/// <param name="price">Price. 0 for market order.</param>
	/// <param name="volume">Volume. If null, <see cref="Volume"/> is used.</param>
	/// <param name="security">Security. If null, <see cref="Security"/> is used.</param>
	/// <returns>Order.</returns>
	public Order CreateOrder(Sides side, decimal price, decimal? volume = null, Security security = null)
	{
		var order = new Order
		{
			Portfolio = Portfolio,
			Security = security ?? Security,
			Side = side,
			Volume = volume ?? Volume,
		};

		if (price == 0)
			order.Type = OrderTypes.Market;
		else
			order.Price = price;

		return order;
	}

	/// <summary>
	/// Buy at market price.
	/// </summary>
	/// <param name="volume">Volume. If null, <see cref="Volume"/> is used.</param>
	/// <param name="security">Security. If null, <see cref="Security"/> is used.</param>
	public Order BuyMarket(decimal? volume = null, Security security = null)
	{
		var order = CreateOrder(Sides.Buy, default, volume, security);
		RegisterOrder(order);
		return order;
	}

	/// <summary>
	/// Sell at market price.
	/// </summary>
	/// <param name="volume">Volume. If null, <see cref="Volume"/> is used.</param>
	/// <param name="security">Security. If null, <see cref="Security"/> is used.</param>
	public Order SellMarket(decimal? volume = null, Security security = null)
	{
		var order = CreateOrder(Sides.Sell, default, volume, security);
		RegisterOrder(order);
		return order;
	}

	/// <summary>
	/// Buy at limit price.
	/// </summary>
	/// <param name="price">Price.</param>
	/// <param name="volume">Volume. If null, <see cref="Volume"/> is used.</param>
	/// <param name="security">Security. If null, <see cref="Security"/> is used.</param>
	public Order BuyLimit(decimal price, decimal? volume = null, Security security = null)
	{
		var order = CreateOrder(Sides.Buy, price, volume, security);
		RegisterOrder(order);
		return order;
	}

	/// <summary>
	/// Sell at limit price.
	/// </summary>
	/// <param name="price">Price.</param>
	/// <param name="volume">Volume. If null, <see cref="Volume"/> is used.</param>
	/// <param name="security">Security. If null, <see cref="Security"/> is used.</param>
	public Order SellLimit(decimal price, decimal? volume = null, Security security = null)
	{
		var order = CreateOrder(Sides.Sell, price, volume, security);
		RegisterOrder(order);
		return order;
	}

	/// <summary>
	/// Close open position by market (register a <see cref="OrderTypes.Market"/> order).
	/// </summary>
	/// <param name="security"><see cref="Security"/>. If not passed, the value from <see cref="Security"/> is used.</param>
	/// <param name="portfolio"><see cref="Portfolio"/>. If not passed, the value from <see cref="Portfolio"/> is used.</param>
	/// <returns>The initialized order object, or <see langword="null"/> when there is no position to close.</returns>
	public Order ClosePosition(Security security = default, Portfolio portfolio = default)
	{
		var position = security is null ? Position : GetPositionValue(security, portfolio) ?? default;

		if (position == 0)
			return null;

		var volume = position.Abs();
		return position > 0 ? SellMarket(volume) : BuyMarket(volume);
	}

	/// <summary>
	/// Cancel all active orders unconditionally (used internally on stop and risk actions, where the public
	/// <see cref="CancelActiveOrders(bool?, Portfolio, Sides?, ExchangeBoard, Security, SecurityTypes?, long?)"/>
	/// would be skipped because the strategy is no longer in the <see cref="ProcessStates.Started"/> state).
	/// </summary>
	private void CancelAllActiveOrders()
	{
		// Bypass the public CancelOrder Started-state guard (runs at stop time / on risk actions);
		// TryMarkCanceled keeps the IsCanceled dedup.
		foreach (var order in OrderProcessor.Orders.Where(o => o.State == OrderStates.Active))
		{
			if (OrderProcessor.TryMarkCanceled(order))
				CancelOrderHandler(order);
		}
	}

	private void TrackOrderLifetime(Order order)
	{
		if (order.Time == default)
			return;

		if (_firstOrderTime == default)
			_firstOrderTime = order.Time;

		_lastOrderTime = order.Time;
		RecycleOrders();
	}

	private void HandleOrderChanged(Order order)
	{
#pragma warning disable CS0618 // the public OrderChanged event is obsolete but still part of the strategy surface.
		OrderChanged?.Invoke(order);
#pragma warning restore CS0618
		OnOrderChanged(order);

		// A non-registration order change contributes its cancellation latency to the running total.
		ChangeLatency(order.LatencyCancellation);
	}

	private void ProcessStrategyPosition(Position position, bool isNew)
	{
		ArgumentNullException.ThrowIfNull(position);

		var security = position.Security;
		var portfolio = position.Portfolio;

		if (security != null)
		{
			var key = (security.ToSecurityId(), portfolio?.Name ?? string.Empty);
			_positions[key] = position.CurrentValue ?? 0;

			if (Security != null && key == (Security.ToSecurityId(), Portfolio?.Name ?? string.Empty))
				_position = position.CurrentValue ?? 0;
		}

		ProcessPositionRisk(position);

		if (isNew)
			_newPosition?.Invoke(position);
		else
			_positionChanged?.Invoke(position);

		ObservePosition();

		foreach (var subscription in Subscriptions.Subscriptions.Where(s => s.SubscriptionMessage is PortfolioLookupMessage))
			PositionReceived?.Invoke(subscription, position);
	}

	private void RaisePositionChanged()
	{
		this.Notify(nameof(Position));
		PositionChanged?.Invoke();
	}

	private void RaisePnLChanged(DateTime eventTime)
	{
		this.Notify(nameof(PnL));
		this.Notify(nameof(NetPnL));
		PnLChanged?.Invoke();

		var subscription = Subscriptions.Subscriptions.FirstOrDefault(s => s.SubscriptionMessage is PortfolioLookupMessage) ?? PortfolioLookup;

#pragma warning disable CS0618 // the PnLReceived event is obsolete but still part of the strategy surface.
		PnLReceived?.Invoke(subscription);
#pragma warning restore CS0618

		if (Portfolio is not null)
			PnLReceived2?.Invoke(subscription, Portfolio, eventTime, PnLManager.RealizedPnL, PnLManager.UnrealizedPnL, Commission);
	}

	// A report is an observation of the equity curve at a moment, and the moment is the strategy's clock -
	// emulation time in a backtest, UTC live. Both reporting paths take it from there, so the period
	// boundaries of the risk-adjusted ratios and the dates of the time-typed stats fall on one clock that
	// cannot go back. A reset is not an observation: it clears the statistics and only notifies.
	private void ObservePosition()
	{
		RaisePositionChanged();

		var time = ((IStrategyHost)this).CurrentTime;

		StatisticManager.AddPosition(time, Position);
		StatisticManager.AddPnL(time, PnLManager.GetPnL(), Commission);
	}

	private void ObservePnL(DateTime eventTime)
	{
		StatisticManager.AddPnL(((IStrategyHost)this).CurrentTime, PnL, Commission);
		RaisePnLChanged(eventTime);
	}

	private void RaiseCommissionChanged()
	{
		this.Notify(nameof(Commission));
		this.Notify(nameof(NetPnL));
		CommissionChanged?.Invoke();
	}

	private void RaiseSlippageChanged()
	{
		this.Notify(nameof(Slippage));
		SlippageChanged?.Invoke();
	}

	private void RaiseLatencyChanged()
	{
		this.Notify(nameof(Latency));
		LatencyChanged?.Invoke();
	}

	// Accumulate the per-order latency (registration / cancellation / edition) into the running total and
	// notify. A null or zero delta is ignored.
	private void ChangeLatency(TimeSpan? diff)
	{
		if (diff is not TimeSpan delta || delta == TimeSpan.Zero)
			return;

		Latency = (Latency ?? TimeSpan.Zero) + delta;
		RaiseLatencyChanged();
	}

	private void RecycleOrders()
	{
		if (OrdersKeepTime == TimeSpan.Zero)
			return;

		var diff = _lastOrderTime - _firstOrderTime;

		if (diff <= _maxOrdersKeepTime)
			return;

		_firstOrderTime = _lastOrderTime - OrdersKeepTime;

		foreach (var order in OrderProcessor.Orders.Where(o => o.State == OrderStates.Done && o.Time < _firstOrderTime))
			_ordersAdjustedByTrade.Remove(order.TransactionId);

		_posManager.RemoveFinishedBefore(_firstOrderTime);
		OrderProcessor.RemoveDoneBefore(_firstOrderTime);
	}

	/// <summary>
	/// Reset all state (orders, trades, positions, PnL, subscriptions).
	/// </summary>
	public void Reset()
	{
		Position[] positions = null;

		// When KeepStatistics is set, preserve the accumulated trading statistics (orders, trades, PnL,
		// positions, risk) across a restart.
		if (!KeepStatistics)
		{
			positions = _posManager.Positions;

			StatisticManager.Reset();
			PnLManager.Reset();
			RiskManager.Reset();
			OrderProcessor.Reset();
			Trades.Reset();
			_posManager.Reset();

			_positions.Clear();
			_position = 0;

			Latency = null;
		}

		Subscriptions.Reset();
		Engine.ForceStop();

		_startedSubscriptions.Clear();
		_refusedSubscriptions.Clear();

		_pendingOwnOrders.Clear();
		_ordersAdjustedByTrade.Clear();
		_portfolioLookup = default;
		_firstOrderTime = default;
		_lastOrderTime = default;
		_maxOrdersKeepTime = TimeSpan.FromTicks((long)(OrdersKeepTime.Ticks * 1.5));
		_isTradingBlocked = false;
		_stopping = false;
		_lastCantTradeReason = default;

		// Reset to Info rather than the default Inherit, so a reset does not emit an extra
		// Info -> Inherit transition on the ErrorState change stream.
		ErrorState = LogLevels.Info;

		var totalWorkingTime = TotalWorkingTime;
		TotalWorkingTime = default;

		if (totalWorkingTime == default)
			this.Notify(nameof(TotalWorkingTime));

		StartedTime = default;

		_protectiveController = default;
		_protectedPositions.Clear();
		_takeProfit = default;
		_stopLoss = default;
		_isStopTrailing = default;
		_takeTimeout = default;
		_stopTimeout = default;
		_protectiveUseMarketOrders = default;
		_isLocalStop = default;
		IsOnline = false;

		OnReseted();
		Reseted?.Invoke();

		if (!KeepStatistics)
		{
			RaisePnLChanged(((IStrategyHost)this).CurrentTime);
			RaiseCommissionChanged();
			RaiseLatencyChanged();
			RaiseSlippageChanged();

			foreach (var position in positions)
			{
				position.CurrentValue = 0;
				_positionChanged?.Invoke(position);
			}

			RaisePositionChanged();
		}
	}

	#region Protection

	/// <summary>
	/// Start position protection.
	/// </summary>
	/// <remarks>
	/// Repeated calls preserve protection of open positions. Updated settings apply to subsequent positions after the previous position closes.
	/// </remarks>
	/// <param name="takeProfit">Take offset.</param>
	/// <param name="stopLoss">Stop offset.</param>
	/// <param name="isStopTrailing">Whether to use a trailing technique.</param>
	/// <param name="takeTimeout">Time limit. If protection has not worked by this time, the position will be closed on the market.</param>
	/// <param name="stopTimeout">Time limit. If protection has not worked by this time, the position will be closed on the market.</param>
	/// <param name="useMarketOrders">Whether to use market orders.</param>
	/// <param name="isLocalStop">Force local stop processing regardless of adapter capabilities.</param>
	public void StartProtection(
		Unit takeProfit, Unit stopLoss,
		bool isStopTrailing = default,
		TimeSpan? takeTimeout = default,
		TimeSpan? stopTimeout = default,
		bool useMarketOrders = default,
		bool isLocalStop = default)
	{
		if (!takeProfit.IsSet() && !stopLoss.IsSet())
			return;

		if (takeTimeout < TimeSpan.Zero)
			throw new ArgumentOutOfRangeException(nameof(takeTimeout), takeTimeout, LocalizedStrings.InvalidValue);

		if (stopTimeout < TimeSpan.Zero)
			throw new ArgumentOutOfRangeException(nameof(stopTimeout), stopTimeout, LocalizedStrings.InvalidValue);

		_protectiveController ??= new() { Parent = this };
		_takeProfit = takeProfit;
		_stopLoss = stopLoss;
		_isStopTrailing = isStopTrailing;
		_takeTimeout = takeTimeout ?? default;
		_stopTimeout = stopTimeout ?? default;
		_protectiveUseMarketOrders = useMarketOrders;
		_isLocalStop = isLocalStop;
	}

	private void ActiveProtection(IProtectivePositionController controller, Security security, Portfolio portfolio, (bool isTake, Sides side, decimal price, decimal volume, OrderCondition condition) info)
	{
		var order = CreateOrder(info.side, info.price, info.volume, security);
		order.Portfolio = portfolio;

		if (info.condition != null)
		{
			order.Type = OrderTypes.Conditional;
			order.Condition = info.condition;
		}
		else
			_protectedPositions[controller] = (security, portfolio, order);

		RegisterOrder(order);
	}

	private void TryActivateProtection(SecurityId securityId, decimal price, DateTime time, bool requireStarted, Subscription source = null)
	{
		if (_protectiveController is null || price <= 0)
			return;

		if (requireStarted && ProcessState != ProcessStates.Started)
			return;

		foreach (var controller in _protectiveController.GetControllers(securityId))
		{
			if (!_protectedPositions.TryGetValue(controller, out var position))
				continue;

			// Only a confirmed cancellation leaves a balance to protect again. The final fill
			// may arrive after Done, and a rejected order must not be retried on every price.
			if (position.exit is not null && position.exit is not { State: OrderStates.Done, Balance: > 0 })
				continue;

			// A single configured price remains a trigger for either direction. When both sides
			// are subscribed, only the bid can close a long and only the ask can close a short.
			if (source?.SubscriptionMessage is MarketDataMessage { BuildField: Level1Fields.BestBidPrice or Level1Fields.BestAskPrice } quote)
			{
				var exitField = controller.Position > 0 ? Level1Fields.BestBidPrice : Level1Fields.BestAskPrice;
				if (quote.BuildField != exitField && Subscriptions.HasQuoteField(securityId, source.DataType, exitField))
					continue;
			}

			if (controller.TryActivate(price, time) is { } info)
				ActiveProtection(controller, position.security, position.portfolio, info);
		}
	}

	private IProtectiveBehaviourFactory GetProtectiveBehaviourFactory(Security security, Portfolio portfolio)
	{
		if (!_isLocalStop && (Connector as Connector)?.Adapter is { } basket && basket.TryGetAdapter(portfolio.Name, out var adapter)
			&& (adapter.IsSupportStopLoss() || adapter.IsSupportTakeProfit()))
		{
			return new ServerProtectiveBehaviourFactory(adapter);
		}

		return new LocalProtectiveBehaviourFactory(security.PriceStep, security.Decimals) { IsExitTracked = true };
	}

	#endregion

	private async ValueTask OnEngineStateChangedAsync(ProcessStates state, CancellationToken cancellationToken)
	{
		// The last market update can arrive between periodic PnL notifications.
		// Consumers detach on Stopped and the stop hook can dispose the strategy.
		if (state == ProcessStates.Stopped && (((IStrategyHost)this).HasPositions || Commission is not null || PnL != 0m))
			ObservePnL(((IStrategyHost)this).CurrentTime);

		if (state == ProcessStates.Stopping)
		{
			if (CancelOrdersWhenStopping)
				OrderProcessor.BeginStop(WaitAllTrades);

			if (UnsubscribeOnStop)
				Subscriptions.UnSubscribeAll(globalAndLocal: false);

			IsOnline = false;
		}
		else if (state == ProcessStates.Stopped)
			Subscriptions.UnSubscribeAll(globalAndLocal: true);

		await OnStateChangedAsync(state, cancellationToken).NoWait();

#pragma warning disable CS0618 // Invoke overrides compiled against the synchronous compatibility hook.
		OnStateChanged(state);
#pragma warning restore CS0618

		this.Notify(nameof(ProcessState));

		if (state == ProcessStates.Stopping && CancelOrdersWhenStopping)
			CancelAllActiveOrders();

		RefreshOnlineState();
		ProcessStateChanged?.Invoke(this);
	}

	#region Virtual hooks

	/// <summary>
	/// Called asynchronously when process state changes.
	/// </summary>
	/// <param name="state">New state.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>A task representing the state transition.</returns>
	protected virtual async ValueTask OnStateChangedAsync(ProcessStates state, CancellationToken cancellationToken)
	{
		switch (state)
		{
			case ProcessStates.Started:
			{
				// StartedTime / TotalWorkingTime measure wall-clock operating time, so use base.CurrentTime:
				// the host CurrentTime is market time and stays default until replay begins.
				var startedTime = base.CurrentTime;
				var notifyStartedTime = StartedTime == startedTime;

				StartedTime = startedTime;

				if (notifyStartedTime)
					this.Notify(nameof(StartedTime));

				TotalWorkingTime = default;
				ErrorState = LogLevels.Info;
				this.Notify(nameof(IsFormed));

				// Seed start-of-run statistic values and the orders-keep window before subscribing the lookups.
				InitStartValues();

				// Subscribe to own transactions (orders/trades) and portfolio/position updates so the connector
				// routes them back through these registered subscriptions. Without this the order/position
				// notifications arrive on a subscription the strategy does not own and CanProcess filters them out.
				Subscriptions.Subscribe(PortfolioLookup, isGlobal: true);
				Subscriptions.Subscribe(OrderLookup, isGlobal: true);

				// Route any exception from the user transition callback to OnError and auto-stop, so a
				// throwing override does not escape the message loop and leave the strategy in Started.
				try
				{
					// Startup can emit trading signals before the first replay message sets the market clock.
					var time = startedTime;

					if (Connector is HistoryEmulationConnector history)
					{
						time = history.CurrentTime;

						if (time == default)
							time = history.HistoryMessageAdapter.StartDate;
					}

					await OnStartedAsync(time, cancellationToken).NoWait();
					OnStarted2(time);

					// What the indicators have to await is done here, before the first value reaches them.
					foreach (var indicator in Indicators.ToArray())
						await indicator.PrepareAsync(cancellationToken).NoWait();
				}
				catch (Exception error)
				{
					await StopAsync(error, cancellationToken).NoWait();
				}

				break;
			}
			case ProcessStates.Stopping:
			{
				// Subscription teardown is performed by the non-virtual engine callback before this hook.
				try
				{
					OnStopping();
				}
				catch (Exception error)
				{
					OnError(error);
				}

				break;
			}
			case ProcessStates.Stopped:
			{
				var totalWorkingTime = TotalWorkingTime;
				var startedTime = StartedTime;

				if (StartedTime != default)
					TotalWorkingTime += base.CurrentTime - StartedTime;

				if (TotalWorkingTime == totalWorkingTime)
					this.Notify(nameof(TotalWorkingTime));

				StartedTime = default;

				if (startedTime == default)
					this.Notify(nameof(StartedTime));

				try
				{
					OnStopped();
				}
				catch (Exception error)
				{
					OnError(error);
				}

				// With DisposeOnStop set the strategy is disposed once it has reached Stopped (used by
				// transient strategies such as quoting).
				if (DisposeOnStop)
					Dispose();

				break;
			}
		}
	}

	/// <summary>
	/// Called when process state changes.
	/// </summary>
	/// <param name="state">New state.</param>
	[Obsolete("Use OnStateChangedAsync instead.")]
	protected virtual void OnStateChanged(ProcessStates state) { }

	/// <summary>
	/// The method is called when the strategy has entered the started state, before <see cref="OnStarted2"/>.
	/// An exception stops the strategy the same way as one thrown from <see cref="OnStarted2"/>.
	/// </summary>
	/// <param name="time">The strategy start time on the replay timeline during backtesting, or wall-clock time in live trading.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns><see cref="ValueTask"/></returns>
	protected virtual ValueTask OnStartedAsync(DateTime time, CancellationToken cancellationToken) => default;

	/// <summary>
	/// The method is called when the strategy has entered the started state.
	/// </summary>
	/// <param name="time">The strategy start time on the replay timeline during backtesting, or wall-clock time in live trading.</param>
	protected virtual void OnStarted2(DateTime time) { }

	/// <summary>
	/// The method is called when the <see cref="ProcessState"/> has taken the
	/// <see cref="ProcessStates.Stopping"/> value. The base unsubscription is performed by the engine
	/// before this call; override to release strategy-specific resources on stop.
	/// </summary>
	protected virtual void OnStopping() { }

	/// <summary>
	/// Seed the start-of-run values that the statistic parameters and the orders-keep window depend on.
	/// </summary>
	protected void InitStartValues()
	{
		var manager = StatisticManager;

		// In a replay the initial deposit can be known before the first portfolio update.
		if ((Portfolio?.CurrentValue ?? Portfolio?.BeginValue) is decimal beginValue)
		{
			foreach (var p in manager.Parameters.OfType<IBeginValueStatisticParameter>())
				p.BeginValue = beginValue;
		}

		foreach (var p in manager.Parameters.OfType<IRiskFreeRateStatisticParameter>())
			p.RiskFreeRate = RiskFreeRate;

		_maxOrdersKeepTime = TimeSpan.FromTicks((long)(OrdersKeepTime.Ticks * 1.5));
	}

	/// <summary>
	/// The method is called at the strategy reset.
	/// </summary>
	protected virtual void OnReseted() { }

	/// <summary>
	/// Get all securities required for the strategy.
	/// </summary>
	/// <returns>Securities.</returns>
	public virtual IEnumerable<(Security sec, DataType dt)> GetWorkingSecurities() => [];

	/// <summary>
	/// Called when current price updated from market data.
	/// </summary>
	protected virtual void OnCurrentPriceUpdated(SecurityId secId, decimal price, DateTime serverTime, DateTime localTime) { }

	/// <summary>
	/// Called when order registered (transitioned from Pending to Active/Done).
	/// </summary>
	/// <param name="order">Registered order.</param>
	protected virtual void OnOrderRegistered(Order order) { }

	/// <summary>
	/// Called just before an order is registered via the connector. Raises <see cref="OrderRegistering"/>.
	/// </summary>
	/// <param name="order">Order about to be registered.</param>
	protected virtual void OnOrderRegistering(Order order)
	{
		OrderRegistering?.Invoke(order);
	}

	/// <summary>
	/// Called just before an order is re-registered (cancel + register new) via the connector.
	/// Raises <see cref="OrderReRegistering"/>.
	/// </summary>
	/// <param name="oldOrder">Order being cancelled.</param>
	/// <param name="newOrder">New order to register.</param>
	protected virtual void OnOrderReRegistering(Order oldOrder, Order newOrder)
	{
		OrderReRegistering?.Invoke(oldOrder, newOrder);
	}

	/// <summary>
	/// Called when order state changed. Driven by the order-tracking pipeline on every non-registration
	/// change of a tracked order (the obsolete <see cref="OrderChanged"/> counterpart). Distinct from
	/// <see cref="OnOrderReceived(Order)"/>, which fires for any update of one of the strategy's own
	/// orders arriving from the connector's order-lookup subscription.
	/// </summary>
	/// <param name="order">Changed order.</param>
	protected virtual void OnOrderChanged(Order order) { }

	/// <summary>
	/// Called when one of the strategy's own orders is updated via the connector's order-lookup
	/// subscription. See <see cref="OnOrderChanged(Order)"/> for the difference between the two.
	/// </summary>
	/// <param name="order">Received order.</param>
	protected virtual void OnOrderReceived(Order order) { }

	/// <summary>
	/// Called when one of the strategy's own trades is received. This is the single user-overridable hook:
	/// the obsolete <see cref="NewMyTrade"/> event is raised alongside it for the same trade (both wired from
	/// the trade pipeline's add), so user code is never invoked twice for one trade.
	/// </summary>
	/// <param name="trade">Received trade.</param>
	protected virtual void OnOwnTradeReceived(MyTrade trade) { }

	/// <summary>
	/// Called when new position appears.
	/// </summary>
	/// <param name="position">New position.</param>
	protected virtual void OnNewPosition(Position position) { }

	/// <summary>
	/// Called when position changes.
	/// </summary>
	/// <param name="position">Changed position.</param>
	protected virtual void OnPositionChanged(Position position) { }

	/// <summary>
	/// Called when order registration fails.
	/// </summary>
	/// <param name="fail">Order failure info.</param>
	protected virtual void OnOrderRegisterFailed(OrderFail fail)
	{
#pragma warning disable CS0618 // the OrderRegisterFailed event is obsolete but still part of the strategy surface.
		OrderRegisterFailed?.Invoke(fail);
#pragma warning restore CS0618
		StatisticManager.AddRegisterFailedOrder(fail);
	}

	/// <summary>
	/// Processing of error, occurred as result of strategy operation.
	/// </summary>
	/// <param name="error">Error.</param>
	protected virtual void OnError(Exception error)
	{
		LastError = error;

		// Feed the error into the risk manager so error-count rules see exceptions.
		ProcessRisk(error.ToErrorMessage());

		Error?.Invoke(this, error);

		LogError(error.ToString());
	}

	/// <summary>
	/// Whether the order can be attached (tracked) by this strategy.
	/// </summary>
	/// <param name="order">Order to check.</param>
	/// <returns><see langword="true"/> if the order belongs to this strategy.</returns>
	protected virtual bool CanAttach(Order order)
	{
		if (order is null)
			throw new ArgumentNullException(nameof(order));

		if (_pendingOwnOrders.Contains(order))
			return true;

		var ownerId = order.StrategyId.IsEmpty() ? order.UserOrderId : order.StrategyId;
		return ownerId.EqualsIgnoreCase(EnsureGetId());
	}

	private string EnsureGetId() => _idStr ??= Id.To<string>();

	private bool IsOwnOrder(Order order)
		=> order is not null && (OrderProcessor.IsTracked(order) || CanAttach(order));

	// A connector can deliver the same transaction on several strategies' subscriptions.
	// Apply the same ownership checks to typed events and SubscriptionReceived.
	private bool CanProcessNotification(Subscription subscription, object value)
	{
		if (!Subscriptions.CanProcess(subscription))
			return false;

		return value switch
		{
			Order order => IsOwnOrder(order),
			OrderFail fail => IsOwnOrder(fail.Order),
			MyTrade trade => trade.Order is { } order && OrderProcessor.IsTracked(order)
				&& (order.StrategyId.IsEmpty() || order.StrategyId.EqualsIgnoreCase(EnsureGetId())),
			// Account-level positions can arrive without a strategy identifier.
			Position position => position.StrategyId.IsEmpty() || position.StrategyId.EqualsIgnoreCase(EnsureGetId()),
			_ => true,
		};
	}

	/// <summary>
	/// Check if can trade with order information.
	/// </summary>
	/// <param name="security">Security to trade.</param>
	/// <param name="portfolio">Portfolio to trade.</param>
	/// <param name="side">Order side.</param>
	/// <param name="volume">Order volume.</param>
	/// <param name="noTradeReason">Reason why trading is not allowed.</param>
	/// <returns>True if trading is allowed.</returns>
	protected virtual bool CanTrade(Security security, Portfolio portfolio, Sides side, decimal volume, out string noTradeReason)
	{
		bool canTrade(out string noTradeReason)
		{
			// Reject new orders the moment a stop is requested, before the Stopping state has round-tripped
			// through the engine.
			if (_stopping)
			{
				noTradeReason = "Strategy is stopping.";
				return false;
			}

			if (ProcessState != ProcessStates.Started)
			{
				noTradeReason = LocalizedStrings.StrategyInStateCannotRegisterOrder.Put(ProcessState);
				return false;
			}

			if (!IsFormed)
			{
				noTradeReason = LocalizedStrings.NonFormed;
				return false;
			}

			var mode = TradingMode;

			if (mode == StrategyTradingModes.Disabled)
			{
				noTradeReason = LocalizedStrings.TradingDisabled;
				return false;
			}

			var currentPosition = GetPositionValue(security, portfolio) ?? 0;

			if (mode == StrategyTradingModes.ReducePositionOnly)
			{
				if (volume > 0)
				{
					var noReducePosition = currentPosition == 0 ||
						currentPosition.GetDirection() == side ||
						currentPosition.Abs() < volume;

					if (noReducePosition)
					{
						noTradeReason = LocalizedStrings.PosConditionReduceOnly;
						return false;
					}
				}
			}
			else if (mode == StrategyTradingModes.LongOnly)
			{
				if (side == Sides.Sell && volume > 0)
				{
					if (currentPosition <= 0)
					{
						noTradeReason = LocalizedStrings.LongOnly;
						return false;
					}

					if (volume > currentPosition)
					{
						noTradeReason = $"{LocalizedStrings.LongOnly}: sell volume ({volume}) exceeds position ({currentPosition})";
						return false;
					}
				}
			}

			if (_isTradingBlocked)
			{
				noTradeReason = LocalizedStrings.TradingDisabled;
				return false;
			}

			noTradeReason = null;
			return true;
		}

		if (!canTrade(out noTradeReason))
		{
			var logLevel = noTradeReason == _lastCantTradeReason ? LogLevels.Verbose : LogLevels.Warning;

			_lastCantTradeReason = noTradeReason;
			this.AddLog(logLevel, () => $"can't send orders: {_lastCantTradeReason}");

			if (logLevel == LogLevels.Warning && ErrorState == LogLevels.Info)
				ErrorState = LogLevels.Warning;

			return false;
		}

		_lastCantTradeReason = null;
		noTradeReason = null;
		return true;
	}

	private void ProcessOrderFail(Order order, Exception error)
	{
		if (order is null)
			throw new ArgumentNullException(nameof(order));

		if (error is null)
			throw new ArgumentNullException(nameof(error));

		order.ApplyNewState(OrderStates.Failed, this);

		var fail = new OrderFail
		{
			Order = order,
			Error = error,
			ServerTime = ((IStrategyHost)this).CurrentTime,
			TransactionId = order.TransactionId,
		};

		OnOrderRegisterFailed(fail);

		foreach (var subscription in Subscriptions.Subscriptions.Where(s => s.DataType == DataType.Transactions))
			OrderRegisterFailReceived?.Invoke(subscription, fail);
	}

	private void PrepareNewOrder(Order order)
	{
		order.Security ??= Security;
		order.Portfolio ??= Portfolio;

		if (order.Comment.IsEmpty())
		{
			switch (CommentMode)
			{
				case StrategyCommentModes.Disabled:
					break;
				case StrategyCommentModes.Id:
					order.Comment = EnsureGetId();
					break;
				case StrategyCommentModes.Name:
					order.Comment = Name;
					break;
				default:
					throw new ArgumentOutOfRangeException(CommentMode.To<string>());
			}
		}

		if (order.UserOrderId.IsEmpty())
			order.UserOrderId = EnsureGetId();

		order.StrategyId = EnsureGetId();
	}

	private static void EnsureActiveOrderBalance(Order order)
	{
		if (order.State == OrderStates.Active && order.Balance == 0 && order.Volume > 0 && (order.GetMatchedVolume() ?? 0) == order.Volume)
			order.Balance = order.Volume;
	}

	private void ApplyTradeToOrder(MyTrade trade)
	{
		var order = trade.Order;
		var volume = trade.Trade.Volume;

		if (volume <= 0 || order.Volume <= 0)
			return;

		EnsureActiveOrderBalance(order);

		order.Balance = (order.Balance - volume).Max(0);

		if (order.Balance == 0)
			order.State = OrderStates.Done;
		else if (order.State is OrderStates.None or OrderStates.Pending)
			order.State = OrderStates.Active;

		OrderProcessor.ProcessOrder(order, isChanging: true);

		var res = _posManager.ProcessOrder(order);

		if (StrategyPositionManager.IsProblem(res) && ErrorState == LogLevels.Info)
			ErrorState = LogLevels.Warning;
	}

	private bool ShouldApplyTradeToOrder(Order order)
	{
		var txId = order.TransactionId;

		if (txId <= 0 || order.State.IsFinal())
			return false;

		if (_ordersAdjustedByTrade.Contains(txId))
			return true;

		if ((order.GetMatchedVolume() ?? 0) > 0)
			return false;

		_ordersAdjustedByTrade.Add(txId);
		return true;
	}

	private void ProcessTrackedTrade(MyTrade trade)
	{
		if (ShouldApplyTradeToOrder(trade.Order))
			ApplyTradeToOrder(trade);
	}

	private void FeedSecurityToPnL(MyTrade trade)
	{
		if (trade.Order.Security is not Security sec)
			return;

		// StepPrice and Multiplier are asked of the market-data provider first so a live definition wins
		// over the security object; TryAdd drops whichever of them stays unresolved.
		PnLManager.UpdateSecurity(new Level1ChangeMessage
		{
			SecurityId = sec.ToSecurityId(),
			ServerTime = CurrentTime,
		}
		.TryAdd(Level1Fields.PriceStep, sec.PriceStep)
		.TryAdd(Level1Fields.StepPrice, this.GetSecurityValue<decimal?>(sec, Level1Fields.StepPrice))
		.TryAdd(Level1Fields.Multiplier, this.GetSecurityValue<decimal?>(sec, Level1Fields.Multiplier) ?? sec.Multiplier));
	}

	private void SubmitNewOrder(Order order, Action submit)
	{
		if (submit is null)
			throw new ArgumentNullException(nameof(submit));

		_pendingOwnOrders.Add(order);

		try
		{
			submit();
		}
		finally
		{
			_pendingOwnOrders.Remove(order);
		}
	}

	#endregion

	#region IPositionProvider

	/// <summary>
	/// Portfolio lookup subscription.
	/// </summary>
	public Subscription PortfolioLookup => _portfolioLookup ??= new(new PortfolioLookupMessage
	{
		StrategyId = EnsureGetId(),
	});

	IEnumerable<Position> IPositionProvider.Positions => _posManager.Positions;

	event Action<Position> IPositionProvider.NewPosition
	{
		add => _newPosition += value;
		remove => _newPosition -= value;
	}

	event Action<Position> IPositionProvider.PositionChanged
	{
		add => _positionChanged += value;
		remove => _positionChanged -= value;
	}

	Position IPositionProvider.GetPosition(Portfolio portfolio, Security security, string strategyId, Sides? side, string clientCode, string depoName, TPlusLimits? limitType)
		=> _posManager.TryGetPosition(security, portfolio);

	#endregion

	#region IStrategyHost

	DateTime IStrategyHost.CurrentTime
		=> _connector is ITimeProvider tp ? tp.CurrentTime : DateTime.UtcNow;

	string IStrategyHost.StrategyId => EnsureGetId();

	bool IStrategyHost.HasPositions => _posManager.Positions.Length > 0;

	bool IStrategyHost.CanRefreshPnL(DateTime time)
	{
		var board = Security?.Board ?? Portfolio?.Board;
		if (board is null)
			return true;

		// Strategy timestamps are UTC. Both the session and its calendar date belong to the board.
		var localTime = time.To(TimeZoneInfo.Utc, board.TimeZone);
		return board.WorkingTime.IsWorkingTime(localTime, out _, out _);
	}

	ValueTask IStrategyHost.SendOutMessageAsync(Message message, CancellationToken cancellationToken)
		=> _connector?.SendOutMessageAsync(message, cancellationToken) ?? default;

	long IStrategyHost.GetNextTransactionId()
		=> _connector?.TransactionIdGenerator?.GetNextId() ?? 0;

	#endregion

	#region Connector wiring

	private RiskActions? ProcessRisk(Message msg)
	{
		var triggeredCnt = 0;

		foreach (var rule in RiskManager.ProcessRules(msg))
		{
			triggeredCnt++;

			LogWarning(LocalizedStrings.ActivatingRiskRule,
				rule.GetType().GetDisplayName(), rule.Title, rule.Action.GetFieldDisplayName());

			// Stop at the first triggered rule: perform its action and return it so the
			// caller can veto the in-flight order. Further rules are not evaluated.
			switch (rule.Action)
			{
				case RiskActions.ClosePositions:
					ClosePosition();
					return rule.Action;
				case RiskActions.StopTrading:
					_isTradingBlocked = true;
					LogInfo(LocalizedStrings.TradingDisabled);
					return rule.Action;
				case RiskActions.CancelOrders:
					CancelAllActiveOrders();
					return rule.Action;
				default:
					throw new InvalidOperationException(rule.Action.ToString());
			}
		}

		// No rule triggered on this pass: if trading was previously blocked, unblock it.
		if (triggeredCnt == 0)
			UnblockTrading();

		return null;
	}

	private void ProcessPositionRisk(Position position)
	{
		// A position is reported on every price move, so its message is built only when a rule will check it.
		if (RiskManager.Rules.Count > 0)
			ProcessRisk(position.ToChangeMessage());
		else
			UnblockTrading();
	}

	private void UnblockTrading()
	{
		if (!_isTradingBlocked)
			return;

		_isTradingBlocked = false;
		LogInfo("Trading unblocked - risk limits no longer exceeded.");
	}

	private void SubscribeConnector()
	{
		_connector.Disconnected += TryFinishStop;
		_connector.OrderReceived += OnConnectorOrderReceived;
		_connector.OwnTradeReceived += OnTradeReceived;
		_connector.PositionReceived += OnPositionReceived;
#pragma warning disable CS0618 // obsolete transaction events are still part of the strategy surface.
		_connector.OrderRegisterFailed += OnConnectorOrderRegisterFailed;
		_connector.OrderCancelFailed += OnConnectorOrderCancelFailed;
		_connector.OrderEdited += OnConnectorOrderEdited;
		_connector.OrderEditFailed += OnConnectorOrderEditFailed;
#pragma warning restore CS0618
		_connector.OrderRegisterFailReceived += OnOrderRegisterFailReceived;
		_connector.OrderCancelFailReceived += OnOrderCancelFailReceived;
		_connector.OrderEditFailReceived += OnOrderEditFailReceived;
		_connector.NewOutMessageAsync += OnNewMessage;
		_connector.CurrentTimeChanged += OnTimeChanged;
		_connector.SubscriptionStarted += OnSubscriptionStarted;
		_connector.SubscriptionOnline += OnSubscriptionOnline;
		_connector.SubscriptionStopped += OnSubscriptionStopped;
		_connector.SubscriptionFailed += OnSubscriptionFailed;
		_connector.SubscriptionReceived += OnSubscriptionReceived;
		_connector.Level1Received += OnLevel1Received;
		_connector.OrderBookReceived += OnOrderBookReceived;
		_connector.TickTradeReceived += OnTickTradeReceived;
		_connector.OrderLogReceived += OnOrderLogReceived;
		_connector.SecurityReceived += OnSecurityReceived;
		_connector.BoardReceived += OnBoardReceived;
		_connector.NewsReceived += OnNewsReceived;
		_connector.CandleReceived += OnCandleReceived;
		_connector.PortfolioReceived += OnPortfolioReceived;
		_connector.DataTypeReceived += OnDataTypeReceived;
	}

	private void UnsubscribeConnector()
	{
		_connector.Disconnected -= TryFinishStop;
		_connector.OrderReceived -= OnConnectorOrderReceived;
		_connector.OwnTradeReceived -= OnTradeReceived;
		_connector.PositionReceived -= OnPositionReceived;
#pragma warning disable CS0618 // obsolete transaction events are still part of the strategy surface.
		_connector.OrderRegisterFailed -= OnConnectorOrderRegisterFailed;
		_connector.OrderCancelFailed -= OnConnectorOrderCancelFailed;
		_connector.OrderEdited -= OnConnectorOrderEdited;
		_connector.OrderEditFailed -= OnConnectorOrderEditFailed;
#pragma warning restore CS0618
		_connector.OrderRegisterFailReceived -= OnOrderRegisterFailReceived;
		_connector.OrderCancelFailReceived -= OnOrderCancelFailReceived;
		_connector.OrderEditFailReceived -= OnOrderEditFailReceived;
		_connector.NewOutMessageAsync -= OnNewMessage;
		_connector.CurrentTimeChanged -= OnTimeChanged;
		_connector.SubscriptionStarted -= OnSubscriptionStarted;
		_connector.SubscriptionOnline -= OnSubscriptionOnline;
		_connector.SubscriptionStopped -= OnSubscriptionStopped;
		_connector.SubscriptionFailed -= OnSubscriptionFailed;
		_connector.SubscriptionReceived -= OnSubscriptionReceived;
		_connector.Level1Received -= OnLevel1Received;
		_connector.OrderBookReceived -= OnOrderBookReceived;
		_connector.TickTradeReceived -= OnTickTradeReceived;
		_connector.OrderLogReceived -= OnOrderLogReceived;
		_connector.SecurityReceived -= OnSecurityReceived;
		_connector.BoardReceived -= OnBoardReceived;
		_connector.NewsReceived -= OnNewsReceived;
		_connector.CandleReceived -= OnCandleReceived;
		_connector.PortfolioReceived -= OnPortfolioReceived;
		_connector.DataTypeReceived -= OnDataTypeReceived;
	}

	private void OnConnectorOrderRegisterFailed(OrderFail fail)
	{
		if (fail?.Order is not Order order)
			return;

		if (order.TransactionId == 0)
			order.TransactionId = fail.TransactionId;

		if (!OrderProcessor.IsTracked(order))
		{
			if (!CanAttach(order))
				return;

			OrderProcessor.TryAttach(order);
		}

		if (order.Time == default)
			order.Time = fail.ServerTime;

		if (order.ServerTime == default)
			order.ServerTime = fail.ServerTime;

		order.ApplyNewState(OrderStates.Failed, this);
		if (ProcessState == ProcessStates.Stopping)
			LastError = fail.Error;
		OnOrderRegisterFailed(fail);
		TryFinishStop();
	}

	private void TryFinishStop()
	{
		if (ProcessState == ProcessStates.Stopping)
			Engine.TryFinalStopAsync(default).NoWait();
	}

	private void OnConnectorOrderCancelFailed(OrderFail fail)
	{
		if (fail?.Order is not Order order)
			return;

		if (order.TransactionId == 0)
			order.TransactionId = fail.TransactionId;

		if (!IsOwnOrder(order))
			return;

		ErrorState = LogLevels.Error;
		if (ProcessState == ProcessStates.Stopping)
			LastError = fail.Error;
#pragma warning disable CS0618 // the OrderCancelFailed event is obsolete but still part of the strategy surface.
		OrderCancelFailed?.Invoke(fail);
#pragma warning restore CS0618
		StatisticManager.AddFailedOrderCancel(fail);
		OrderProcessor.CompleteCancellation(order, fail.ServerTime, fail.Error ?? new InvalidOperationException(LocalizedStrings.ErrorCancelling));
		TryFinishStop();
	}

	private void OnConnectorOrderEdited(long transactionId, Order order)
	{
		if (OrderProcessor.IsTracked(order))
		{
#pragma warning disable CS0618 // the OrderEdited event is obsolete but still part of the strategy surface.
			OrderEdited?.Invoke(transactionId, order);
#pragma warning restore CS0618

			// A tracked order contributes its edition latency to the running total.
			ChangeLatency(order.LatencyEdition);
		}
	}

	private void OnConnectorOrderEditFailed(long transactionId, OrderFail fail)
	{
		if (fail?.Order is Order order && OrderProcessor.IsTracked(order))
		{
#pragma warning disable CS0618 // the OrderEditFailed event is obsolete but still part of the strategy surface.
			OrderEditFailed?.Invoke(transactionId, fail);
#pragma warning restore CS0618
		}
	}

	/// <summary>
	/// Handle order received from the connector. This is the pipeline callback wired to
	/// <see cref="ISubscriptionProvider.OrderReceived"/>; the user-overridable hook is <see cref="OnOrderReceived(Order)"/>.
	/// </summary>
	public void OnConnectorOrderReceived(Subscription sub, Order order)
	{
		if (!CanProcessNotification(sub, order))
			return;

		EnsureActiveOrderBalance(order);
		OrderProcessor.TryAttach(order);
		OrderProcessor.ProcessOrder(order, isChanging: true);

		OrderReceived?.Invoke(sub, order);

		if (order.Volume > 0)
		{
			EnsureActiveOrderBalance(order);
			var res = _posManager.ProcessOrder(order);

			if (StrategyPositionManager.IsProblem(res) && ErrorState == LogLevels.Info)
				ErrorState = LogLevels.Warning;
		}

		// The user hook fires only for updates arriving on the order-lookup subscription.
		if (sub == OrderLookup)
			OnOrderReceived(order);

		if (order.State.IsFinal())
			TryFinishStop();
	}

	/// <summary>
	/// Handle trade received from connector.
	/// </summary>
	public void OnTradeReceived(Subscription sub, MyTrade trade)
	{
		if (!CanProcessNotification(sub, trade))
			return;

		if (!Trades.TryAdd(trade, _beforeTradeProcessing))
			return;

		OrderProcessor.AddReceivedVolume(trade.Order, trade.Trade.Volume);

		OwnTradeReceived?.Invoke(sub, trade);

		ProcessRisk(trade.ToMessage());
		if (trade.Order.State.IsFinal())
			TryFinishStop();
	}

	/// <summary>
	/// Handle position received from connector.
	/// </summary>
	public void OnPositionReceived(Subscription sub, Position pos)
	{
		if (!CanProcessNotification(sub, pos))
			return;

		Positions.Process(pos);

		ProcessPositionRisk(pos);
	}

	private void OnSubscriptionStarted(Subscription subscription)
	{
		if (!Subscriptions.CanProcess(subscription))
			return;

		_startedSubscriptions.Add(subscription);
		_refusedSubscriptions.Remove(subscription);

		SubscriptionStarted?.Invoke(subscription);
		RefreshOnlineState();
	}

	private void OnSubscriptionOnline(Subscription subscription)
	{
		if (!Subscriptions.CanProcess(subscription))
			return;

		SubscriptionOnline?.Invoke(subscription);
		RefreshOnlineState();
	}

	private void OnSubscriptionStopped(Subscription subscription, Exception error)
	{
		if (!Subscriptions.CanProcess(subscription))
			return;

		SubscriptionStopped?.Invoke(subscription, error);
		RefreshOnlineState();
	}

	private void OnSubscriptionFailed(Subscription subscription, Exception error, bool isSubscribe)
	{
		if (!Subscriptions.CanProcess(subscription))
			return;

		if (!isSubscribe)
			Subscriptions.UnsubscriptionFailed(subscription);
		else if (!_startedSubscriptions.Contains(subscription))
			_refusedSubscriptions.Add(subscription);

		SubscriptionFailed?.Invoke(subscription, error, isSubscribe);
		RefreshOnlineState();
	}

	private void OnSubscriptionReceived(Subscription subscription, object value)
	{
		if (SubscriptionReceived is null)
			return;

		if (value is Order { State: OrderStates.Done, Balance: 0, Volume: <= 0 } && subscription.DataType == DataType.Transactions)
			return;

		if (CanProcessNotification(subscription, value))
			SubscriptionReceived?.Invoke(subscription, value);
	}

	private void OnLevel1Received(Subscription subscription, Level1ChangeMessage value)
	{
		if (Subscriptions.CanProcess(subscription))
			Level1Received?.Invoke(subscription, value);
	}

	private void OnOrderBookReceived(Subscription subscription, IOrderBookMessage value)
	{
		if (Subscriptions.CanProcess(subscription))
			OrderBookReceived?.Invoke(subscription, value);
	}

	private void OnTickTradeReceived(Subscription subscription, ITickTradeMessage value)
	{
		if (Subscriptions.CanProcess(subscription))
			TickTradeReceived?.Invoke(subscription, value);
	}

	private void OnOrderLogReceived(Subscription subscription, IOrderLogMessage value)
	{
		if (Subscriptions.CanProcess(subscription))
			OrderLogReceived?.Invoke(subscription, value);
	}

	private void OnSecurityReceived(Subscription subscription, Security value)
	{
		if (Subscriptions.CanProcess(subscription))
			SecurityReceived?.Invoke(subscription, value);
	}

	private void OnBoardReceived(Subscription subscription, ExchangeBoard value)
	{
		if (Subscriptions.CanProcess(subscription))
			BoardReceived?.Invoke(subscription, value);
	}

	private void OnNewsReceived(Subscription subscription, News value)
	{
		if (Subscriptions.CanProcess(subscription))
			NewsReceived?.Invoke(subscription, value);
	}

	private void OnCandleReceived(Subscription subscription, ICandleMessage value)
	{
		if (Subscriptions.CanProcess(subscription))
		{
			TryActivateProtection(value.SecurityId, value.ClosePrice, ((IStrategyHost)this).CurrentTime, requireStarted: true);
			CandleReceived?.Invoke(subscription, value);
		}
	}

	private void OnPortfolioReceived(Subscription subscription, Portfolio value)
	{
		if (Subscriptions.CanProcess(subscription))
			PortfolioReceived?.Invoke(subscription, value);
	}

	private void OnDataTypeReceived(Subscription subscription, DataType value)
	{
		if (Subscriptions.CanProcess(subscription))
			DataTypeReceived?.Invoke(subscription, value);
	}

	private void RefreshOnlineState()
	{
		// A subscription refused before it got going will never come online, and must not keep the strategy offline on the
		// data it has.
		var isOnline = ProcessState == ProcessStates.Started &&
			Subscriptions.Subscriptions
				.Where(subscription => !subscription.SubscriptionMessage.IsHistoryOnly() && !_refusedSubscriptions.Contains(subscription))
				.All(subscription => subscription.State == SubscriptionStates.Online);

		IsOnline = isOnline;
	}

	// Whether the strategy asks for market data that was not refused before it got going.
	internal bool HasMarketData
		=> Subscriptions.Subscriptions.Any(subscription => subscription.DataType.IsMarketData && !_refusedSubscriptions.Contains(subscription));

	/// <summary>
	/// Handle order registration failure from connector.
	/// </summary>
	public void OnOrderRegisterFailReceived(Subscription sub, OrderFail fail)
	{
		if (CanProcessNotification(sub, fail))
			OrderRegisterFailReceived?.Invoke(sub, fail);
	}

	/// <summary>
	/// Handle order cancellation failure from connector.
	/// </summary>
	public void OnOrderCancelFailReceived(Subscription sub, OrderFail fail)
	{
		if (CanProcessNotification(sub, fail))
			OrderCancelFailReceived?.Invoke(sub, fail);
	}

	/// <summary>
	/// Handle order edit failure from connector.
	/// </summary>
	public void OnOrderEditFailReceived(Subscription sub, OrderFail fail)
	{
		if (CanProcessNotification(sub, fail))
			OrderEditFailReceived?.Invoke(sub, fail);
	}

	/// <summary>
	/// Handle new outgoing message from connector.
	/// </summary>
	public async ValueTask OnNewMessage(Message msg, CancellationToken ct)
	{
		if (msg is StrategyEngine.StrategyStateMessage { StrategyId: null or "" })
			return;

		if (_isStopRequested)
		{
			_isStopRequested = false;
			await StopAsync(ct).NoWait();
		}

		_isProcessingConnectorMessage = true;

		try
		{
			await Engine.OnMessageAsync(msg, ct).NoWait();
		}
		finally
		{
			_isProcessingConnectorMessage = false;
		}
	}

	private void OnTimeChanged(TimeSpan diff)
	{
		_currentTimeChanged?.Invoke(diff);
	}

	/// <inheritdoc />
	public override DateTime CurrentTime => ((IStrategyHost)this).CurrentTime;

	DateTime ITimeProvider.CurrentTime => ((IStrategyHost)this).CurrentTime;

	event Action<TimeSpan> ITimeProvider.CurrentTimeChanged
	{
		add => _currentTimeChanged += value;
		remove => _currentTimeChanged -= value;
	}

	void INotifyPropertyChangedEx.NotifyPropertyChanged(string info)
		=> PropertyChanged?.Invoke(this, info);

	/// <inheritdoc />
	protected override void DisposeManaged()
	{
		// Detaching the connector unsubscribes its event handlers.
		Connector = null;

		Parameters.Dispose();

		_posManager.PositionProcessed -= ProcessStrategyPosition;

		StatisticManager.Dispose();

		base.DisposeManaged();
	}

	#endregion
}
