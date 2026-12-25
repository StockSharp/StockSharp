namespace StockSharp.Algo.Indicators;

/// <summary>
/// Wave Trend Oscillator.
/// </summary>
[Display(
	ResourceType = typeof(LocalizedStrings),
	Name = LocalizedStrings.WTOKey,
	Description = LocalizedStrings.WaveTrendOscillatorKey)]
[IndicatorIn(typeof(CandleIndicatorValue))]
[Doc("topics/api/indicators/list_of_indicators/wave_trend_oscillator.html")]
[IndicatorOut(typeof(IWaveTrendOscillatorValue))]
public class WaveTrendOscillator : BaseComplexIndicator<IWaveTrendOscillatorValue>
{
	private readonly ChannelAveragePriceOscillator _capo = new();
	private readonly ExponentialMovingAverage _esa = new() { Length = 10 };
	private readonly ExponentialMovingAverage _d = new() { Length = 14 };
	private readonly SimpleMovingAverage _sma = new() { Length = 3 };

	/// <summary>
	/// WT1 line.
	/// </summary>
	[Browsable(false)]
	public WaveTrendLine Wt1 { get; } = new() { Name = "WT1" };

	/// <summary>
	/// WT2 line.
	/// </summary>
	[Browsable(false)]
	public WaveTrendLine Wt2 { get; } = new() { Name = "WT1" };

	/// <summary>
	/// Initializes a new instance of the <see cref="WaveTrendOscillator"/>.
	/// </summary>
	public WaveTrendOscillator()
	{
		AddInner(Wt1);
		AddInner(Wt2);
	}

	/// <inheritdoc />
	public override IndicatorMeasures Measure => IndicatorMeasures.Percent;

	/// <summary>
	/// ESA period.
	/// </summary>
	[Display(
		ResourceType = typeof(LocalizedStrings),
		Name = LocalizedStrings.EMAKey,
		Description = LocalizedStrings.ExponentialMovingAverageKey,
		GroupName = LocalizedStrings.GeneralKey)]
	[BasicSetting]
	public int EsaPeriod
	{
		get => _esa.Length;
		set
		{
			_esa.Length = value;
			Reset();
		}
	}

	/// <summary>
	/// D period.
	/// </summary>
	[Display(
		ResourceType = typeof(LocalizedStrings),
		Name = LocalizedStrings.PeriodKey,
		Description = LocalizedStrings.PeriodKey,
		GroupName = LocalizedStrings.GeneralKey)]
	[BasicSetting]
	public int DPeriod
	{
		get => _d.Length;
		set
		{
			_d.Length = value;
			Reset();
		}
	}

	/// <summary>
	/// Average period for WT2.
	/// </summary>
	[Display(
		ResourceType = typeof(LocalizedStrings),
		Name = LocalizedStrings.SMAKey,
		Description = LocalizedStrings.SimpleMovingAverageKey,
		GroupName = LocalizedStrings.GeneralKey)]
	[BasicSetting]
	public int AveragePeriod
	{
		get => _sma.Length;
		set
		{
			_sma.Length = value;
			Reset();
		}
	}

	/// <inheritdoc />
	public override int NumValuesToInitialize => _esa.NumValuesToInitialize + _d.NumValuesToInitialize - 1;

	/// <inheritdoc />
	protected override IIndicatorValue OnProcess(IIndicatorValue input)
	{
		var capoValue = _capo.Process(input);
		var esaValue = _esa.Process(capoValue);

		var result = new WaveTrendOscillatorValue(this, input.Time);

		if (_esa.IsFormed)
		{
			var capo = capoValue.ToDecimal(Source);
			var esa = esaValue.ToDecimal(Source);

			var d = _d.Process(input, (capo - esa).Abs());

			if (_d.IsFormed)
			{
				var dValue = d.ToDecimal(Source);

				if (dValue == 0)
					return result;

				var ci = (capo - esa) / (0.015m * dValue);
				var wt1 = ci;
				var wt2 = _sma.Process(input, ci).ToDecimal(Source);

				result.Add(Wt1, Wt1.Process(wt1, input.Time, input.IsFinal));
				result.Add(Wt2, Wt2.Process(wt2, input.Time, input.IsFinal));

				if (input.IsFinal)
					IsFormed = true;
			}
		}

		return result;
	}

	/// <inheritdoc />
	public override void Reset()
	{
		_capo.Reset();
		_esa.Reset();
		_d.Reset();
		_sma.Reset();

		base.Reset();
	}

	/// <inheritdoc />
	public override async Task SaveAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		await base.SaveAsync(storage, cancellationToken);

		storage.SetValue(nameof(EsaPeriod), EsaPeriod);
		storage.SetValue(nameof(DPeriod), DPeriod);
		storage.SetValue(nameof(AveragePeriod), AveragePeriod);
	}

	/// <inheritdoc />
	public override async Task LoadAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		await base.LoadAsync(storage, cancellationToken);

		EsaPeriod = storage.GetValue<int>(nameof(EsaPeriod));
		DPeriod = storage.GetValue<int>(nameof(DPeriod));
		AveragePeriod = storage.GetValue<int>(nameof(AveragePeriod));
	}

	/// <inheritdoc />
	public override string ToString() => $"{base.ToString()} ESA={EsaPeriod} D={DPeriod} Avg={AveragePeriod}";

	/// <inheritdoc />
	protected override IWaveTrendOscillatorValue CreateValue(DateTime time)
		=> new WaveTrendOscillatorValue(this, time);
}

/// <summary>
/// Channel Average Price Oscillator (CAPO) indicator.
/// </summary>
[IndicatorHidden]
public class ChannelAveragePriceOscillator : BaseIndicator
{
	/// <inheritdoc />
	protected override IIndicatorValue OnProcess(IIndicatorValue input)
	{
		if (input.IsFinal)
			IsFormed = true;

		var candle = input.ToCandle();
		var capo = candle.GetTypicalPrice();
		return new DecimalIndicatorValue(this, capo, input.Time);
	}
}

/// <summary>
/// Wave Trend line.
/// </summary>
[IndicatorHidden]
public class WaveTrendLine : BaseIndicator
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
/// <see cref="WaveTrendOscillator"/> indicator value.
/// </summary>
public interface IWaveTrendOscillatorValue : IComplexIndicatorValue
{
	/// <summary>
	/// Gets the first Wavetrend line value.
	/// </summary>
	IIndicatorValue Wt1Value { get; }

	/// <summary>
	/// Gets the first Wavetrend line value.
	/// </summary>
	[Browsable(false)]
	decimal? Wt1 { get; }

	/// <summary>
	/// Gets the second Wavetrend line value.
	/// </summary>
	IIndicatorValue Wt2Value { get; }

	/// <summary>
	/// Gets the second Wavetrend line value.
	/// </summary>
	[Browsable(false)]
	decimal? Wt2 { get; }
}

/// <summary>
/// Wave Trend Oscillator indicator value implementation.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="WaveTrendOscillatorValue"/> class.
/// </remarks>
/// <param name="indicator">The parent Wave Trend Oscillator indicator.</param>
/// <param name="time">Time associated with this indicator value.</param>
public class WaveTrendOscillatorValue(WaveTrendOscillator indicator, DateTime time) : ComplexIndicatorValue<WaveTrendOscillator>(indicator, time), IWaveTrendOscillatorValue
{
	/// <inheritdoc />
	public IIndicatorValue Wt1Value => this[TypedIndicator.Wt1];
	/// <inheritdoc />
	public decimal? Wt1 => Wt1Value.ToNullableDecimal(TypedIndicator.Source);

	/// <inheritdoc />
	public IIndicatorValue Wt2Value => this[TypedIndicator.Wt2];
	/// <inheritdoc />
	public decimal? Wt2 => Wt2Value.ToNullableDecimal(TypedIndicator.Source);

	/// <inheritdoc />
	public override string ToString() => $"Wt1={Wt1}, Wt2={Wt2}";
}
