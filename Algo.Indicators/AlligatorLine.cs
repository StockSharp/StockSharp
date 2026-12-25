namespace StockSharp.Algo.Indicators;

/// <summary>
/// The realization of one of indicator lines Alligator (Jaw, Teeth, and Lips).
/// </summary>
[IndicatorIn(typeof(CandleIndicatorValue))]
[IndicatorHidden]
public class AlligatorLine : DecimalLengthIndicator
{
	private readonly MedianPrice _medianPrice;
	private readonly SmoothedMovingAverage _sma;

	/// <summary>
	/// Initializes a new instance of the <see cref="AlligatorLine"/>.
	/// </summary>
	public AlligatorLine()
	{
		_medianPrice = new();
		_sma = new();
	}

	private int _shift = 1;

	/// <summary>
	/// Shift to the future.
	/// </summary>
	[Display(
		ResourceType = typeof(LocalizedStrings),
		Name = LocalizedStrings.ShiftKey,
		Description = LocalizedStrings.ShiftToFutureKey,
		GroupName = LocalizedStrings.GeneralKey)]
	[BasicSetting]
	public int Shift
	{
		get => _shift;
		set
		{
			if (value < 1)
				throw new ArgumentOutOfRangeException(nameof(value), value, LocalizedStrings.InvalidValue);

			_shift = value;
			Reset();
		}
	}

	/// <inheritdoc />
	protected override int GetCapacity() => Shift + 1;

	/// <inheritdoc />
	public override void Reset()
	{
		_sma.Length = Length;
		_medianPrice.Reset();

		base.Reset();
	}

	/// <inheritdoc />
	protected override bool CalcIsFormed() => Buffer.Count > Shift;

	/// <inheritdoc />
	public override int NumValuesToInitialize => base.NumValuesToInitialize + Shift;

	/// <inheritdoc />
	protected override decimal? OnProcessDecimal(IIndicatorValue input)
	{
		var smaResult = _sma.Process(_medianPrice.Process(input));

		if (_sma.IsFormed & input.IsFinal)
		{
			//если кол-во в буфере больше Shift, то первое значение отдали в прошлый раз, удалим его.
			if (Buffer.Count > Shift)
				Buffer.PopFront();

			Buffer.PushBack(smaResult.ToDecimal(Source));
		}

		return Buffer.Count > Shift
			? Buffer[input.IsFinal ? 0 : 1.Min(Buffer.Count - 1)]
			: null;
	}

	/// <inheritdoc />
	public override async Task LoadAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		await base.LoadAsync(storage, cancellationToken);
		Shift = storage.GetValue<int>(nameof(Shift));
	}

	/// <inheritdoc />
	public override async Task SaveAsync(SettingsStorage storage, CancellationToken cancellationToken)
	{
		await base.SaveAsync(storage, cancellationToken);
		storage.SetValue(nameof(Shift), Shift);
	}

	/// <inheritdoc />
	public override string ToString() => $"{base.ToString()}, Shift={Shift}";
}