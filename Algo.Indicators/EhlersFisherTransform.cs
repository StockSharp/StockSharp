namespace StockSharp.Algo.Indicators;

/// <summary>
/// Ehlers Fisher Transform indicator.
/// </summary>
[Display(
	ResourceType = typeof(LocalizedStrings),
	Name = LocalizedStrings.EFTKey,
	Description = LocalizedStrings.EhlersFisherTransformKey)]
[IndicatorIn(typeof(CandleIndicatorValue))]
[Doc("topics/api/indicators/list_of_indicators/ehlers_fisher_transform.html")]
[IndicatorOut(typeof(IEhlersFisherTransformValue))]
public class EhlersFisherTransform : BaseComplexIndicator<IEhlersFisherTransformValue>
{
	private readonly DecimalBuffer _prices = new(1) { Stats = CircularBufferStats.Min | CircularBufferStats.Max };
	private decimal _prevValue;
	private decimal _currValue;

	/// <summary>
	/// Main line.
	/// </summary>
	[Browsable(false)]
	public EhlersFisherTransformLine MainLine { get; }

	/// <summary>
	/// Trigger line.
	/// </summary>
	[Browsable(false)]
	public EhlersFisherTransformLine TriggerLine { get; }

	/// <summary>
	/// Initializes a new instance of the <see cref="EhlersFisherTransform"/>.
	/// </summary>
	public EhlersFisherTransform()
	{
		MainLine = new();
		TriggerLine = new();

		AddInner(MainLine);
		AddInner(TriggerLine);

		Length = 10;
	}

	private int _length;

	/// <summary>
	/// Length of period.
	/// </summary>
	[Display(
		ResourceType = typeof(LocalizedStrings),
		Name = LocalizedStrings.PeriodKey,
		Description = LocalizedStrings.IndicatorPeriodKey,
		GroupName = LocalizedStrings.GeneralKey)]
	[BasicSetting]
	public int Length
	{
		get => _length;
		set
		{
			if (value < 1)
				throw new ArgumentOutOfRangeException(nameof(value), value, LocalizedStrings.InvalidValue);

			_length = value;

			Reset();
		}
	}

	/// <inheritdoc />
	public override IndicatorMeasures Measure => IndicatorMeasures.MinusOnePlusOne;

	/// <inheritdoc />
	public override int NumValuesToInitialize => base.NumValuesToInitialize + Length - 1;

	/// <inheritdoc />
	protected override IIndicatorValue OnProcess(IIndicatorValue input)
	{
		var price = input.ToCandle().GetMedianPrice();
		var result = new EhlersFisherTransformValue(this, input.Time);
		decimal high, low;

		if (input.IsFinal)
		{
			_prices.PushBack(price);

			if (_prices.Count < Length)
				return result;

			high = _prices.Max.Value;
			low = _prices.Min.Value;
		}
		else
		{
			if (_prices.Count < Length - 1)
				return result;

			// Preview the same window a final push would produce without advancing the buffer.
			high = low = price;
			for (var i = _prices.Count - (Length - 1); i < _prices.Count; i++)
			{
				high = high.Max(_prices[i]);
				low = low.Min(_prices[i]);
			}
		}

		var centered = high == low ? 0m : (price - low) / (high - low) - 0.5m;
		var value = (0.66m * centered + 0.67m * _prevValue).Min(0.999m).Max(-0.999m);
		var fisher = 0.5m * (decimal)Math.Log((double)((1m + value) / (1m - value))) + 0.5m * _currValue;

		result.Add(MainLine, MainLine.Process(input, fisher));
		result.Add(TriggerLine, TriggerLine.Process(input, _currValue));

		if (input.IsFinal)
		{
			_currValue = fisher;
			_prevValue = value;
		}

		return result;
	}

	/// <inheritdoc />
	public override void Reset()
	{
		_prices.Capacity = Length;
		_prevValue = 0;
		_currValue = 0;

		base.Reset();
	}

	/// <inheritdoc />
	public override async Task LoadAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		await base.LoadAsync(storage, cancellationToken);
		Length = storage.GetValue<int>(nameof(Length));
	}

	/// <inheritdoc />
	public override async Task SaveAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		await base.SaveAsync(storage, cancellationToken);
		storage.SetValue(nameof(Length), Length);
	}

	/// <inheritdoc />
	public override string ToString() => base.ToString() + " " + Length;

	/// <inheritdoc />
	protected override IEhlersFisherTransformValue CreateValue(DateTime time)
		=> new EhlersFisherTransformValue(this, time);
}

/// <summary>
/// Represents a single line of the Ehlers Fisher Transform indicator.
/// </summary>
[IndicatorHidden]
public class EhlersFisherTransformLine : BaseIndicator
{
	/// <inheritdoc />
	protected override IIndicatorValue OnProcess(IIndicatorValue input)
	{
		if (input.IsFinal)
			IsFormed = true;

		return input;
	}
}

/// <summary>
/// <see cref="EhlersFisherTransform"/> indicator value.
/// </summary>
public interface IEhlersFisherTransformValue : IComplexIndicatorValue
{
	/// <summary>
	/// Gets the main line value.
	/// </summary>
	IIndicatorValue MainLineValue { get; }

	/// <summary>
	/// Gets the main line value.
	/// </summary>
	[Browsable(false)]
	decimal? MainLine { get; }

	/// <summary>
	/// Gets the trigger line value.
	/// </summary>
	IIndicatorValue TriggerLineValue { get; }

	/// <summary>
	/// Gets the trigger line value.
	/// </summary>
	[Browsable(false)]
	decimal? TriggerLine { get; }
}

/// <summary>
/// EhlersFisherTransform indicator value implementation.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="EhlersFisherTransformValue"/> class.
/// </remarks>
/// <param name="indicator">The parent EhlersFisherTransform indicator.</param>
/// <param name="time">Time associated with this indicator value.</param>
public class EhlersFisherTransformValue(EhlersFisherTransform indicator, DateTime time) : ComplexIndicatorValue<EhlersFisherTransform>(indicator, time), IEhlersFisherTransformValue
{
	/// <inheritdoc />
	public IIndicatorValue MainLineValue => this[TypedIndicator.MainLine];
	/// <inheritdoc />
	public decimal? MainLine => MainLineValue.ToNullableDecimal(TypedIndicator.Source);

	/// <inheritdoc />
	public IIndicatorValue TriggerLineValue => this[TypedIndicator.TriggerLine];
	/// <inheritdoc />
	public decimal? TriggerLine => TriggerLineValue.ToNullableDecimal(TypedIndicator.Source);

	/// <inheritdoc />
	public override string ToString() => $"MainLine={MainLine}, TriggerLine={TriggerLine}";
}
