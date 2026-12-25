namespace StockSharp.Diagram.Elements;

/// <summary>
/// Order registering element.
/// </summary>
[Display(
	ResourceType = typeof(LocalizedStrings),
	Name = LocalizedStrings.OrderRegisteringKey,
	Description = LocalizedStrings.OrderRegisteringDescKey,
	GroupName = LocalizedStrings.OrdersKey
)]
[Doc("topics/designer/strategies/using_visual_designer/elements/orders/register.html")]
public class OrderRegisterDiagramElement : OrderRegisterBaseDiagramElement
{
	private readonly DiagramSocket _securitySocket;
	private readonly DiagramSocket _portfolioSocket;
	private readonly DiagramSocket _volumeSocket;
	private DiagramSocket _priceSocket;

	private readonly OrderOutputs _outputs;

	/// <inheritdoc />
	public override Guid TypeId { get; } = "3038FF97-D9C6-4EF5-8A8B-280E4C754CB8".To<Guid>();

	/// <inheritdoc />
	public override string IconName { get; } = "ShoppingCartAdd";

	private readonly DiagramElementParam<Sides> _direction;

	/// <summary>
	/// Direction.
	/// </summary>
	public Sides Direction
	{
		get => _direction.Value;
		set => _direction.Value = value;
	}

	private readonly DiagramElementParam<bool> _isMarket;

	/// <summary>
	/// Market order type.
	/// </summary>
	public bool IsMarket
	{
		get => _isMarket.Value;
		set => _isMarket.Value = value;
	}

	private readonly DiagramElementParam<bool> _zeroAsMarket;

	/// <summary>
	/// Zero price makes market order.
	/// </summary>
	public bool ZeroAsMarket
	{
		get => _zeroAsMarket.Value;
		set => _zeroAsMarket.Value = value;
	}

	private readonly DiagramElementParam<bool> _shrinkPrice;

	/// <summary>
	/// Shrink order price.
	/// </summary>
	public bool ShrinkPrice
	{
		get => _shrinkPrice.Value;
		set => _shrinkPrice.Value = value;
	}

	private readonly DiagramElementParam<DateTime?> _expiryDate;

	/// <summary>
	/// Order expiry time. The default is <see langword="null" />, which mean (GTC).
	/// </summary>
	public DateTime? ExpiryDate
	{
		get => _expiryDate.Value;
		set => _expiryDate.Value = value;
	}

	private readonly DiagramElementParam<decimal?> _slippage;

	/// <summary>
	/// Slippage in trade price.
	/// </summary>
	public decimal? Slippage
	{
		get => _slippage.Value;
		set => _slippage.Value = value;
	}

	private readonly DiagramElementParam<OrderConditionSettings> _conditionalSettings;

	/// <summary>
	/// <see cref="OrderConditionSettings"/>
	/// </summary>
	public OrderConditionSettings ConditionalSettings
	{
		get => _conditionalSettings.Value;
		set => _conditionalSettings.Value = value;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="OrderRegisterDiagramElement"/>.
	/// </summary>
	public OrderRegisterDiagramElement()
	{
		_securitySocket		= AddInput(StaticSocketIds.Security, LocalizedStrings.Security, DiagramSocketType.Security, index: 0);
		UpdatePriceSocket(true);
		_portfolioSocket	= AddInput(StaticSocketIds.Portfolio, LocalizedStrings.Portfolio, DiagramSocketType.Portfolio, index: 4);
		_volumeSocket		= AddInput(StaticSocketIds.Volume, LocalizedStrings.Volume, DiagramSocketType.Unit, index: 3);

		_outputs = new(this, StaticSocketIds.Order);

		_direction = AddParam(nameof(Direction), Sides.Buy)
			.SetBasic(true)
			.SetDisplay(LocalizedStrings.Order, LocalizedStrings.Direction, LocalizedStrings.PosSide, 30)
			.SetOnValueChangedHandler(_ => UpdateElementName());

		_isMarket = AddParam<bool>(nameof(IsMarket))
			.SetBasic(true)
			.SetDisplay(LocalizedStrings.Order, LocalizedStrings.Market, LocalizedStrings.PosOpenByMarket, 50)
			.SetOnValueChangedHandler(_ => UpdatePriceSocket());

		_zeroAsMarket = AddParam<bool>(nameof(ZeroAsMarket))
			.SetBasic(true)
			.SetDisplay(LocalizedStrings.Order, LocalizedStrings.ZeroPrice, LocalizedStrings.ZeroAsMarket, 60);

		_expiryDate = AddParam(nameof(ExpiryDate), (DateTime?)null)
			.SetDisplay(LocalizedStrings.ExtraConditions, LocalizedStrings.Expiration, LocalizedStrings.OrderExpirationTime, 100);

		_conditionalSettings = AddParam<OrderConditionSettings>(nameof(ConditionalSettings))
			.SetDisplay(LocalizedStrings.ExtraConditions, LocalizedStrings.ConditionalOrder, LocalizedStrings.ConditionalOrder, 130);

		_shrinkPrice = AddParam(nameof(ShrinkPrice), true)
			.SetDisplay(LocalizedStrings.ExtraConditions, LocalizedStrings.ShrinkPrice, LocalizedStrings.ShrinkPrice, 150);

		_slippage = AddParam(nameof(Slippage), (decimal?)null)
			.SetDisplay(LocalizedStrings.ExtraConditions, LocalizedStrings.Slippage, LocalizedStrings.SlippageTrade, 150);
	}

	/// <inheritdoc />
	protected override void OnPrepare()
	{
		if (!IsMarket && _priceSocket?.IsConnected != true)
			throw new InvalidOperationException(LocalizedStrings.OrderPriceNotSpecified);

		base.OnPrepare();
	}

	/// <inheritdoc />
	protected override void OnProcess(DateTime time, IDictionary<DiagramSocket, DiagramSocketValue> values, DiagramSocketValue source)
	{
		if (!CanProcess(values))
			return;

		var security = Strategy.Security;

		if (values.TryGetValue(_securitySocket, out var securityValue))
			security = securityValue.GetValue<Security>();

		if (security == null || security.IsAllSecurity())
			throw new InvalidOperationException(LocalizedStrings.SecurityNotSpecified);

		var portfolio = Strategy.Portfolio;

		if (values.TryGetValue(_portfolioSocket, out var portfolioValue))
			portfolio = portfolioValue.GetValue<Portfolio>();

		if (portfolio is null)
			throw new InvalidOperationException(LocalizedStrings.PortfolioNotSpecified);

		if (_volumeSocket is null || !values.TryGetValue(_volumeSocket, out var volumeValue))
			throw new InvalidOperationException(LocalizedStrings.OrderVolumeNotSpecified);

		var volume = volumeValue.GetValue<decimal>();

		DiagramSocketValue priceValue = null;

		if (!IsMarket && (_priceSocket is null || !values.TryGetValue(_priceSocket, out priceValue)))
			throw new InvalidOperationException(LocalizedStrings.OrderPriceNotSpecified);

		var price = priceValue?.GetValue<decimal>();

		LogVerbose("Order dir={0}, vol={1}, price={2}", Direction, volume, price);

		var order = new Order
		{
			Portfolio = portfolio,
			Security = security,
			Side = Direction,
			Type = IsMarket || (ZeroAsMarket && (price ?? 0) == 0) ? OrderTypes.Market : OrderTypes.Limit,
			Volume = volume,
			ClientCode = ClientCode,
			BrokerCode = BrokerCode,
			IsManual = IsManual,
			MarginMode = MarginMode,
			IsMarketMaker = IsMarketMaker,
			TimeInForce = TimeInForce,
			ExpiryDate = ExpiryDate,
			Slippage = Slippage,
			Comment = Comment,
		};

		if (_conditionalSettings.Value?.AdapterType != null)
		{
			var adapterProvider = ServicesRegistry.AdapterProvider;

			var adapter = adapterProvider
					.PossibleAdapters
					.FirstOrDefault(p => p.GetType() == _conditionalSettings.Value.AdapterType)	??
					throw new InvalidOperationException($"Adapter {_conditionalSettings.Value.AdapterType} not found.");

			order.Type = OrderTypes.Conditional;
			order.Condition = adapter.CreateOrderCondition();

			foreach (var p in _conditionalSettings.Value.Parameters)
				order.Condition.Parameters[p.Key] = p.Value;
		}

		if (order.Type != OrderTypes.Market)
		{
			price ??= 0;

			if (ShrinkPrice)
				price = security.ShrinkPrice(price.Value);

			order.Price = price.Value;
		}

		_outputs.Track(order);
		Strategy.RegisterOrder(order);
	}

	/// <inheritdoc />
	protected override void LoadState(SettingsStorage storage)
	{
		base.LoadState(storage);

		UpdatePriceSocket();
	}

	private void UpdatePriceSocket(bool force = false)
	{
		var needPrice = force || !IsMarket;

		if (needPrice == (_priceSocket != null))
			return;

		if (needPrice)
			_priceSocket = AddInput(StaticSocketIds.Price, LocalizedStrings.Price, DiagramSocketType.Unit, index: 1);
		else
		{
			RemoveSocket(_priceSocket);
			_priceSocket = null;
		}
	}

	private void UpdateElementName()
	{
		SetElementName(Direction.GetDisplayName());
	}
}
