namespace StockSharp.Algo.Indicators;

/// <summary>
/// The signaling part of indicator <see cref="RelativeVigorIndex"/>.
/// </summary>
[IndicatorHidden]
public class RelativeVigorIndexSignal : DecimalLengthIndicator
{
	/// <summary>
	/// Initializes a new instance of the <see cref="RelativeVigorIndexSignal"/>.
	/// </summary>
	public RelativeVigorIndexSignal()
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
	protected override decimal? OnProcessDecimal(IIndicatorValue input)
	{
		var value = input.ToDecimal(Source);

		if (input.IsFinal)
			Buffer.PushBack(value);

		return IsFormed
			? RelativeVigorIndex.WeightedSum(Buffer, value, input.IsFinal) / (2m * (Length - 1))
			: null;
	}
}
