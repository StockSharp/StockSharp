namespace StockSharp.Diagram.Elements;

/// <summary>
/// Order replacing element.
/// </summary>
[Display(
	ResourceType = typeof(LocalizedStrings),
	Name = LocalizedStrings.OrderReplacingKey,
	Description = LocalizedStrings.OrderReplacingKey,
	GroupName = LocalizedStrings.OrdersKey
)]
[Doc("topics/designer/strategies/using_visual_designer/elements/orders/modify.html")]
public class OrderReplaceDiagramElement : OrderBaseDiagramElement
{
	private readonly DiagramSocket _priceSocket;
	private readonly DiagramSocket _volumeSocket;

	private readonly OrderOutputs _outputs;

	private Order _order;

	/// <inheritdoc />
	public override Guid TypeId { get; } = "3CB7ED18-DE35-4B4E-AA09-C04A83F8F7DD".To<Guid>();

	/// <inheritdoc />
	public override string IconName { get; } = "ShoppingCartMove";

	private readonly DiagramElementParam<bool> _shrinkPrice;

	/// <summary>
	/// Shrink order price.
	/// </summary>
	public bool ShrinkPrice
	{
		get => _shrinkPrice.Value;
		set => _shrinkPrice.Value = value;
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

	/// <summary>
	/// Initializes a new instance of the <see cref="OrderReplaceDiagramElement"/>.
	/// </summary>
	public OrderReplaceDiagramElement()
	{
		AddInput(StaticSocketIds.Order, LocalizedStrings.Order, DiagramSocketType.Order, OnOrderProcess);

		_priceSocket = AddInput(StaticSocketIds.Price, LocalizedStrings.Price, DiagramSocketType.Unit);
		_volumeSocket = AddInput(StaticSocketIds.Volume, LocalizedStrings.Volume, DiagramSocketType.Unit);

		_outputs = new(this, StaticSocketIds.Output);

		_shrinkPrice = AddParam(nameof(ShrinkPrice), true)
			.SetDisplay(LocalizedStrings.Order, LocalizedStrings.ShrinkPrice, LocalizedStrings.ShrinkPrice, 90);

		_zeroAsMarket = AddParam<bool>(nameof(ZeroAsMarket))
			.SetBasic(true)
			.SetDisplay(LocalizedStrings.Order, LocalizedStrings.ZeroPrice, LocalizedStrings.ZeroAsMarket, 91);
	}

	/// <inheritdoc/>
	protected override void OnReseted()
	{
		base.OnReseted();

		_order = default;
	}

	private void OnOrderProcess(DiagramSocketValue value)
	{
		_order = (Order)value.Value;
	}

	/// <inheritdoc />
	protected override void OnProcess(DateTime time, IDictionary<DiagramSocket, DiagramSocketValue> values, DiagramSocketValue source)
	{
		if (!CanProcess(values))
			return;

		if (_order?.State != OrderStates.Active)
			return;

		if (!values.TryGetValue(_priceSocket, out var priceValue))
			throw new InvalidOperationException(LocalizedStrings.OrderPriceNotSpecified);

		var price = priceValue.GetValue<decimal>();

		var volume = values.TryGetValue(_volumeSocket)?.GetValue<decimal>();

		if (price != 0 && ShrinkPrice)
			price = _order.Security.ShrinkPrice(price);

		var clone = _order.ReRegisterClone(price, volume);

		if (price == 0 && ZeroAsMarket)
			clone.Type = OrderTypes.Market;

		_outputs.Track(clone);
		Strategy.ReRegisterOrder(_order, clone);
		_order = null;
	}
}