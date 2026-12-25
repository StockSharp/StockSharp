namespace StockSharp.Algo.Indicators;

/// <summary>
/// Bollinger band.
/// </summary>
public class BollingerBand : BaseIndicator
{
	private readonly DecimalLengthIndicator _ma;
	private readonly StandardDeviation _dev;
	private decimal _width;

	/// <summary>
	/// Initializes a new instance of the <see cref="BollingerBand"/>.
	/// </summary>
	/// <param name="ma">Moving Average.</param>
	/// <param name="dev">Standard deviation.</param>
	public BollingerBand(DecimalLengthIndicator ma, StandardDeviation dev)
	{
		_ma = ma ?? throw new ArgumentNullException(nameof(ma));
		_dev = dev ?? throw new ArgumentNullException(nameof(dev));
	}

	/// <inheritdoc />
	public override int NumValuesToInitialize => _ma.NumValuesToInitialize.Max(_dev.NumValuesToInitialize);

	/// <summary>
	/// Channel width.
	/// </summary>
	[BasicSetting]
	public decimal Width
	{
		get => _width;
		set
		{
			_width = value;
			Reset();
		}
	}

	/// <inheritdoc />
	protected override IIndicatorValue OnProcess(IIndicatorValue input)
	{
		if (input.IsFinal && _ma.IsFormed && _dev.IsFormed)
			IsFormed = true;

		return new DecimalIndicatorValue(this, _ma.GetCurrentValue() + (Width * _dev.GetCurrentValue()), input.Time);
	}

	/// <inheritdoc />
	public override async Task LoadAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		await base.LoadAsync(storage, cancellationToken);
		Width = storage.GetValue<decimal>(nameof(Width));
	}

	/// <inheritdoc />
	public override async Task SaveAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		await base.SaveAsync(storage, cancellationToken);
		storage.SetValue(nameof(Width), Width);
	}

	/// <inheritdoc />
	public override string ToString() => base.ToString() + $" W={Width}";
}
