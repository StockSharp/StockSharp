namespace StockSharp.Algo.Indicators;

/// <summary>
/// Momentum of Moving Average indicator.
/// </summary>
[Display(
	ResourceType = typeof(LocalizedStrings),
	Name = LocalizedStrings.MOMAKey,
	Description = LocalizedStrings.MomentumOfMovingAverageKey)]
[Doc("topics/api/indicators/list_of_indicators/momentum_of_moving_average.html")]
public class MomentumOfMovingAverage : SimpleMovingAverage
{
	/// <summary>
	/// Initializes a new instance of the <see cref="MomentumOfMovingAverage"/>.
	/// </summary>
	public MomentumOfMovingAverage()
	{
		Length = 14;
		MomentumPeriod = 10;
	}

	/// <inheritdoc />
	public override IndicatorMeasures Measure => IndicatorMeasures.Percent;

	private int _momentumPeriod;

	/// <summary>
	/// Momentum period.
	/// </summary>
	[Display(
		ResourceType = typeof(LocalizedStrings),
		Name = LocalizedStrings.MomentumKey,
		Description = LocalizedStrings.MomentumKey,
		GroupName = LocalizedStrings.GeneralKey)]
	[BasicSetting]
	public int MomentumPeriod
	{
		get => _momentumPeriod;
		set
		{
			_momentumPeriod = value;
			Reset();
		}
	}

	/// <inheritdoc />
	protected override decimal? OnProcessDecimal(IIndicatorValue input)
	{
		var maValue = base.OnProcessDecimal(input);

		if (IsFormed && maValue is not null)
		{
			var ma = maValue.Value;

			decimal firstBuffer;

			if (input.IsFinal)
			{
				Buffer.PushBack(ma);
				firstBuffer = Buffer[0];
			}
			else
			{
				if (Buffer.Count < 2)
					return null;

				firstBuffer = Buffer[1];
			}

			if (firstBuffer != 0)
			{
				var momentum = (ma - firstBuffer) / firstBuffer * 100;
				return momentum;
			}
		}

		return null;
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
	public override string ToString() => $"{base.ToString()} Mom={MomentumPeriod}";
}