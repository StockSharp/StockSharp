namespace StockSharp.Algo.Indicators;

/// <summary>
/// The weight-average part of indicator <see cref="RelativeVigorIndex"/>.
/// </summary>
[IndicatorIn(typeof(CandleIndicatorValue))]
[IndicatorHidden]
public class RelativeVigorIndexAverage : DecimalLengthIndicator
{
	private readonly DecimalBuffer _ranges = new(4) { Stats = CircularBufferStats.Sum };

	/// <summary>
	/// Initializes a new instance of the <see cref="RelativeVigorIndexAverage"/>.
	/// </summary>
	public RelativeVigorIndexAverage()
	{
		Buffer.Stats = CircularBufferStats.Sum;
		Length = 4;
	}

	/// <inheritdoc />
	public override int Length
	{
		get => base.Length;
		set
		{
			ArgumentOutOfRangeException.ThrowIfLessThan(value, 4);
			base.Length = value;
		}
	}

	/// <inheritdoc />
	public override void Reset()
	{
		_ranges.Capacity = Length;
		base.Reset();
	}

	/// <inheritdoc />
	protected override decimal? OnProcessDecimal(IIndicatorValue input)
	{
		var candle = input.ToCandle();
		var change = candle.ClosePrice - candle.OpenPrice;
		var range = candle.HighPrice - candle.LowPrice;

		if (input.IsFinal)
		{
			Buffer.PushBack(change);
			_ranges.PushBack(range);
		}

		if (!IsFormed)
			return null;

		var up = RelativeVigorIndex.WeightedSum(Buffer, change, input.IsFinal);
		var down = RelativeVigorIndex.WeightedSum(_ranges, range, input.IsFinal);
		return down == 0 ? up / (2m * (Length - 1)) : up / down;
	}
}
