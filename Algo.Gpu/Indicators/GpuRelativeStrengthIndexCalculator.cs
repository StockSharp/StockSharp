namespace StockSharp.Algo.Gpu.Indicators;

/// <summary>
/// Parameter set for GPU Relative Strength Index (RSI) calculation.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="GpuRsiParams"/> struct.
/// </remarks>
/// <param name="length">RSI length.</param>
/// <param name="priceType">Price type.</param>
[StructLayout(LayoutKind.Sequential)]
public struct GpuRsiParams(int length, byte priceType) : IGpuIndicatorParams
{
	/// <summary>
	/// RSI period length.
	/// </summary>
	public int Length = length;

	/// <summary>
	/// Price type to extract from candles.
	/// </summary>
	public byte PriceType = priceType;

	/// <inheritdoc />
	public readonly void FromIndicator(IIndicator indicator)
	{
		Unsafe.AsRef(in this).PriceType = (byte)(indicator.Source ?? Level1Fields.ClosePrice);

		if (indicator is RelativeStrengthIndex rsi)
		{
			Unsafe.AsRef(in this).Length = rsi.Length;
		}
	}
}

/// <summary>
/// GPU calculator for Relative Strength Index (RSI).
/// </summary>
public class GpuRelativeStrengthIndexCalculator : GpuIndicatorCalculatorBase<RelativeStrengthIndex, GpuRsiParams, GpuIndicatorResult>
{
	private readonly Action<Index2D, ArrayView<GpuCandle>, ArrayView<GpuIndicatorResult>, ArrayView<int>, ArrayView<int>, ArrayView<GpuRsiParams>> _kernel;

	/// <summary>
	/// Initializes a new instance of the <see cref="GpuRelativeStrengthIndexCalculator"/> class.
	/// </summary>
	/// <param name="context">ILGPU context.</param>
	/// <param name="accelerator">ILGPU accelerator.</param>
	public GpuRelativeStrengthIndexCalculator(Context context, Accelerator accelerator)
		: base(context, accelerator)
	{
		_kernel = Accelerator.LoadAutoGroupedStreamKernel
			<Index2D, ArrayView<GpuCandle>, ArrayView<GpuIndicatorResult>, ArrayView<int>, ArrayView<int>, ArrayView<GpuRsiParams>>(RsiParamsSeriesKernel);
	}

	/// <inheritdoc />
	public override GpuIndicatorResult[][][] Calculate(GpuCandle[][] candlesSeries, GpuRsiParams[] parameters)
	{
		ArgumentNullException.ThrowIfNull(candlesSeries);
		ArgumentNullException.ThrowIfNull(parameters);

		if (candlesSeries.Length == 0)
			throw new ArgumentOutOfRangeException(nameof(candlesSeries));
		if (parameters.Length == 0)
			throw new ArgumentOutOfRangeException(nameof(parameters));

		var seriesCount = candlesSeries.Length;

		var totalSize = 0;
		var seriesOffsets = new int[seriesCount];
		var seriesLengths = new int[seriesCount];

		for (var s = 0; s < seriesCount; s++)
		{
			seriesOffsets[s] = totalSize;
			var len = candlesSeries[s]?.Length ?? 0;
			seriesLengths[s] = len;
			totalSize += len;
		}

		var flatCandles = new GpuCandle[totalSize];
		var offset = 0;
		for (var s = 0; s < seriesCount; s++)
		{
			var len = seriesLengths[s];
			if (len > 0)
			{
				Array.Copy(candlesSeries[s], 0, flatCandles, offset, len);
				offset += len;
			}
		}

		using var inputBuffer = Accelerator.Allocate1D(flatCandles);
		using var offsetsBuffer = Accelerator.Allocate1D(seriesOffsets);
		using var lengthsBuffer = Accelerator.Allocate1D(seriesLengths);
		using var paramsBuffer = Accelerator.Allocate1D(parameters);
		using var outputBuffer = Accelerator.Allocate1D<GpuIndicatorResult>(totalSize * parameters.Length);

		var extent = new Index2D(parameters.Length, seriesCount);
		_kernel(extent, inputBuffer.View, outputBuffer.View, offsetsBuffer.View, lengthsBuffer.View, paramsBuffer.View);
		Accelerator.Synchronize();

		var flatResults = outputBuffer.GetAsArray1D();

		var result = new GpuIndicatorResult[seriesCount][][];
		for (var s = 0; s < seriesCount; s++)
		{
			var len = seriesLengths[s];
			result[s] = new GpuIndicatorResult[parameters.Length][];
			for (var p = 0; p < parameters.Length; p++)
			{
				var arr = new GpuIndicatorResult[len];
				for (var i = 0; i < len; i++)
				{
					var globalIdx = seriesOffsets[s] + i;
					var resIdx = p * flatCandles.Length + globalIdx;
					arr[i] = flatResults[resIdx];
				}
				result[s][p] = arr;
			}
		}

		return result;
	}

	/// <summary>
	/// ILGPU kernel: RSI computation for multiple series and parameter sets. One thread processes one (parameter, series) pair.
	/// </summary>
	private static void RsiParamsSeriesKernel(
		Index2D index,
		ArrayView<GpuCandle> flatCandles,
		ArrayView<GpuIndicatorResult> flatResults,
		ArrayView<int> offsets,
		ArrayView<int> lengths,
		ArrayView<GpuRsiParams> parameters)
	{
		var paramIdx = index.X;
		var seriesIdx = index.Y;

		var offset = offsets[seriesIdx];
		var len = lengths[seriesIdx];
		if (len <= 0)
		{
			return;
		}

		var prm = parameters[paramIdx];
		var L = prm.Length;
		if (L <= 0)
		{
			L = 1;
		}

		var priceType = (Level1Fields)prm.PriceType;

		var rsi = new GpuRsiState();

		for (var i = 0; i < len; i++)
		{
			var globalIdx = offset + i;
			var candle = flatCandles[globalIdx];
			var value = rsi.Update(ExtractPrice(candle, priceType), L);
			flatResults[paramIdx * flatCandles.Length + globalIdx] = new GpuIndicatorResult
			{
				Time = candle.Time,
				Value = value,
				IsFormed = (byte)(float.IsNaN(value) ? 0 : 1),
			};
		}
	}
}

/// <summary>
/// Wilder RSI for a single input stream, shared by standalone and composite GPU indicators.
/// </summary>
internal struct GpuRsiState
{
	private bool _initialized;
	private float _previous;
	private float _gain;
	private float _loss;
	private float _lastRsi;
	private int _changes;

	internal float Update(float value, int length)
	{
		if (!_initialized)
		{
			_previous = value;
			_lastRsi = 50f;
			_initialized = true;
			return float.NaN;
		}

		var delta = value - _previous;
		_previous = value;
		var gain = delta > 0f ? delta : 0f;
		var loss = delta < 0f ? -delta : 0f;

		if (_changes < length)
		{
			_gain += gain;
			_loss += loss;

			if (++_changes < length)
				return float.NaN;

			_gain /= length;
			_loss /= length;
		}
		else
		{
			_gain = (_gain * (length - 1) + gain) / length;
			_loss = (_loss * (length - 1) + loss) / length;

			// A flat bar keeps the last RSI, including when a one-period average drops to zero.
			if (delta == 0f)
				return _lastRsi;
		}

		var sum = _gain + _loss;

		if (sum != 0f)
			_lastRsi = 100f * _gain / sum;

		return _lastRsi;
	}
}
