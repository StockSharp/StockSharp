namespace StockSharp.Diagram.Elements;

using StockSharp.Algo.Strategies.Quoting;

/// <summary>
/// Options quoting types.
/// </summary>
public enum OptionsQuotingTypes
{
	/// <summary>
	/// Option volatility quoting.
	/// </summary>
	[Display(ResourceType = typeof(LocalizedStrings), Name = LocalizedStrings.VolatilityKey)]
	Volalitity,

	/// <summary>
	/// Option theoretical price quoting.
	/// </summary>
	[Display(ResourceType = typeof(LocalizedStrings), Name = LocalizedStrings.TheorPriceKey)]
	TheorPrice,
}

/// <summary>
/// Options quoting diagram element.
/// </summary>
[Display(
	ResourceType = typeof(LocalizedStrings),
	Name = LocalizedStrings.QuotingKey,
	Description = LocalizedStrings.OptionsQuotingDiagramElementKey,
	GroupName = LocalizedStrings.OptionsKey
)]
[Doc("topics/designer/strategies/using_visual_designer/elements/options/options_quoting.html")]
public class OptionsQuotingDiagramElement : OptionsBaseModelDiagramElement<IBlackScholes>
{
	private readonly DiagramSocket _outputSocket;

	private QuotingProcessor _processor;
	private Subscription _prices;
	private decimal? _volume;

	/// <inheritdoc />
	public override Guid TypeId { get; } = "20ACF36B-7793-48C2-B717-565E5FB7090E".To<Guid>();

	/// <inheritdoc />
	public override string IconName { get; } = "OptionChart";

	private readonly DiagramElementParam<OptionsQuotingTypes> _quotingType;

	/// <summary>
	/// Quoting type.
	/// </summary>
	public OptionsQuotingTypes QuotingType
	{
		get => _quotingType.Value;
		set => _quotingType.Value = value;
	}

	private readonly DiagramElementParam<Sides> _quotingSide;

	/// <summary>
	/// Quoting direction.
	/// </summary>
	public Sides QuotingSide
	{
		get => _quotingSide.Value;
		set => _quotingSide.Value = value;
	}

	private readonly DiagramElementParam<decimal?> _min;

	/// <summary>
	/// Min.
	/// </summary>
	public decimal? Min
	{
		get => _min.Value;
		set => _min.Value = value;
	}

	private readonly DiagramElementParam<decimal?> _max;

	/// <summary>
	/// Max.
	/// </summary>
	public decimal? Max
	{
		get => _max.Value;
		set => _max.Value = value;
	}

	/// <summary>
	/// Initializes a new instance of the <see cref="OptionsQuotingDiagramElement"/>.
	/// </summary>
	public OptionsQuotingDiagramElement()
	{
		AddInput(StaticSocketIds.Volume, LocalizedStrings.Volume, DiagramSocketType.Unit, OnProcessVolume);

		_outputSocket = AddOutput(StaticSocketIds.Output, LocalizedStrings.Order, DiagramSocketType.Order);

		_quotingType = AddParam(nameof(QuotingType), OptionsQuotingTypes.Volalitity)
			.SetBasic(true)
			.SetDisplay(LocalizedStrings.Options, LocalizedStrings.Quoting, LocalizedStrings.Quoting + ".", 10);

		_quotingSide = AddParam(nameof(QuotingSide), Sides.Buy)
			.SetBasic(true)
			.SetDisplay(LocalizedStrings.Options, LocalizedStrings.Direction, LocalizedStrings.DirBuyOrSell, 20);

		_min = AddParam<decimal?>(nameof(Min), null)
			.SetBasic(true)
			.SetDisplay(LocalizedStrings.Options, LocalizedStrings.Minimum, LocalizedStrings.Minimum + ".", 30);

		_max = AddParam<decimal?>(nameof(Max), null)
			.SetBasic(true)
			.SetDisplay(LocalizedStrings.Options, LocalizedStrings.Maximum, LocalizedStrings.Maximum + ".", 40);
	}

	private void OnProcessVolume(DiagramSocketValue value)
	{
		var volume = value.GetValue<decimal>();

		if (_volume == volume)
			return;

		_volume = volume;
		UpdateQuoting();
	}

	/// <inheritdoc />
	protected override void ProcessModel(DiagramSocketValue value)
	{
		var previous = Model;
		base.ProcessModel(value);

		if (!ReferenceEquals(previous, Model))
			UpdateQuoting();
	}

	private void UpdateQuoting()
	{
		StopQuoting();

		if (_volume is not > 0 || Model is null)
			return;

		// The strategy can run on a future while the model prices one of its options.
		if (Model is BasketBlackScholes || Model.Option is not { } option)
			throw new InvalidOperationException(LocalizedStrings.SecurityNotSpecified);

		IQuotingBehavior behavior = QuotingType switch
		{
			OptionsQuotingTypes.Volalitity => new VolatilityQuotingBehavior(new(Min ?? 0, Max ?? 100), Model),
			OptionsQuotingTypes.TheorPrice => new TheorPriceQuotingBehavior(new(Min ?? Max ?? 0, Max ?? Min ?? 0)),
			_ => throw new InvalidOperationException(QuotingType.ToString()),
		};

		_processor = new(behavior, option, Strategy.Portfolio, QuotingSide, _volume.Value, Strategy.Volume, default, Strategy, Strategy, Strategy, Strategy, Strategy, Strategy.IsFormedAndOnlineAndAllowTrading, true, false)
		{
			Parent = this
		};

		_processor.Finished += OnProcessorFinished;
		_processor.OrderRegistered += OnProcessOrderRegistered;

		try
		{
			var source = QuotingType == OptionsQuotingTypes.TheorPrice ? option : (Model as BlackScholes)?.UnderlyingAsset;
			if (source is not null)
			{
				_prices = new(DataType.Level1, source);
				Strategy.Subscribe(_prices);
			}

			_processor.Start();
		}
		catch
		{
			StopQuoting();
			throw;
		}
	}

	private void OnProcessorFinished(bool success)
		=> StopQuoting();

	private void StopQuoting()
	{
		if (_processor is not { } processor)
			return;

		_processor = null;
		processor.Finished -= OnProcessorFinished;
		processor.OrderRegistered -= OnProcessOrderRegistered;
		processor.Dispose();

		if (_prices is { } prices)
		{
			_prices = null;
			Strategy.UnSubscribe(prices);
		}
	}

	private void OnProcessOrderRegistered(Order order)
		=> RaiseProcessOutput(_outputSocket, order.ServerTime, order);

	/// <inheritdoc />
	protected override void OnStop()
	{
		StopQuoting();
		base.OnStop();
	}

	/// <inheritdoc />
	protected override void OnReseted()
	{
		StopQuoting();
		_volume = default;
		base.OnReseted();
	}
}