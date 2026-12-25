namespace StockSharp.Algo.Indicators;

/// <summary>
/// Relative Momentum Index (RMI).
/// </summary>
[Display(
	ResourceType = typeof(LocalizedStrings),
	Name = LocalizedStrings.RMIKey,
	Description = LocalizedStrings.RelativeMomentumIndexKey)]
[Doc("topics/api/indicators/list_of_indicators/relative_momentum_index.html")]
public class RelativeMomentumIndex : DecimalLengthIndicator
{
	private readonly CircularBuffer<decimal> _prices = new(1);
	private readonly SimpleMovingAverage _upMomentumSma = new();
	private readonly SimpleMovingAverage _downMomentumSma = new();

	/// <summary>
	/// Initializes a new instance of the <see cref="RelativeMomentumIndex"/>.
	/// </summary>
	public RelativeMomentumIndex()
	{
		Length = 14;
		MomentumPeriod = 3;
	}

	private int _momentumPeriod;

	/// <summary>
	/// Momentum period.
	/// </summary>
	[Display(
		ResourceType = typeof(LocalizedStrings),
		Name = LocalizedStrings.MomentumKey,
		Description = LocalizedStrings.PeriodKey,
		GroupName = LocalizedStrings.GeneralKey)]
	[BasicSetting]
	public int MomentumPeriod
	{
		get => _momentumPeriod;
		set
		{
			if (value < 1)
				throw new ArgumentOutOfRangeException(nameof(value), value, LocalizedStrings.InvalidValue);

			_momentumPeriod = value;
			Reset();
		}
	}

	/// <inheritdoc />
	public override IndicatorMeasures Measure => IndicatorMeasures.Percent;

	/// <inheritdoc />
	protected override bool CalcIsFormed() => _upMomentumSma.IsFormed;

	/// <inheritdoc />
	public override int NumValuesToInitialize => base.NumValuesToInitialize + MomentumPeriod;

	/// <inheritdoc />
	protected override decimal? OnProcessDecimal(IIndicatorValue input)
	{
		var price = input.ToDecimal(Source);

		if (input.IsFinal)
		{
			_prices.PushBack(price);
		}

		if (_prices.Count > MomentumPeriod)
		{
			var previousPrice = _prices[_prices.Count - 1 - MomentumPeriod];
			var upMoment = (price - previousPrice).Max(0);
			var downMoment = (previousPrice - price).Max(0);

			var upValue = _upMomentumSma.Process(input, upMoment);
			var downValue = _downMomentumSma.Process(input, downMoment);

			if (IsFormed)
			{
				var up = upValue.ToDecimal(Source);
				var down = downValue.ToDecimal(Source);

				var den = up + down;

				if (den != 0)
				{
					var rmi = 100m * up / den;
					return rmi;
				}
			}
		}

		return null;
	}

	/// <inheritdoc />
	public override void Reset()
	{
		_prices.Clear();
		_downMomentumSma.Length = _upMomentumSma.Length = Length;
		_prices.Capacity = Length + MomentumPeriod;

		base.Reset();
	}

	/// <inheritdoc />
	public override async Task SaveAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		await base.SaveAsync(storage, cancellationToken);
		storage.SetValue(nameof(MomentumPeriod), MomentumPeriod);
	}

	/// <inheritdoc />
	public override async Task LoadAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		await base.LoadAsync(storage, cancellationToken);
		MomentumPeriod = storage.GetValue<int>(nameof(MomentumPeriod));
	}

	/// <inheritdoc />
	public override string ToString() => $"{base.ToString()} M={MomentumPeriod}";
}