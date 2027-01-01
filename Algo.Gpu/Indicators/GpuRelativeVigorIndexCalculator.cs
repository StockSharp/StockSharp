namespace StockSharp.Algo.Gpu.Indicators;

/// <summary>
/// Parameter set for GPU Relative Vigor Index (RVI) calculation.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="GpuRelativeVigorIndexParams"/> struct.
/// </remarks>
/// <param name="averageLength">Length of the weighted average part.</param>
/// <param name="signalLength">Length of the weighted signal part.</param>
[StructLayout(LayoutKind.Sequential)]
public struct GpuRelativeVigorIndexParams(int averageLength, int signalLength) : IGpuIndicatorParams
{
	/// <summary>
	/// Length of the weighted average part.
	/// </summary>
	public int AverageLength = averageLength;

	/// <summary>
	/// Length of the weighted signal part.
	/// </summary>
	public int SignalLength = signalLength;

	/// <inheritdoc />
	public readonly void FromIndicator(IIndicator indicator)
	{
		if (indicator is RelativeVigorIndex rvi)
		{
			Unsafe.AsRef(in this).AverageLength = rvi.Average.Length;
			Unsafe.AsRef(in this).SignalLength = rvi.Signal.Length;
		}
	}
}

/// <summary>
/// GPU result for Relative Vigor Index (RVI) calculation.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuRelativeVigorIndexResult : IGpuIndicatorResult
{
	/// <summary>
	/// Time in <see cref="DateTime.Ticks"/>.
	/// </summary>
	public long Time;

	/// <summary>
	/// Weighted average value of the RVI.
	/// </summary>
	public float Average;

	/// <summary>
	/// Weighted signal value of the RVI.
	/// </summary>
	public float Signal;

	/// <summary>
	/// Is indicator formed (byte to be GPU-friendly).
	/// </summary>
	public byte IsFormed;

	readonly long IGpuIndicatorResult.Time => Time;
	readonly byte IGpuIndicatorResult.IsFormed => IsFormed;

	/// <inheritdoc />
	public readonly IIndicatorValue ToValue(IIndicator indicator)
	{
		var time = this.GetTime();
		var isFormed = this.GetIsFormed();

		var rvi = (RelativeVigorIndex)indicator;

		if (Average.IsNaN() || Signal.IsNaN())
		{
			return new RelativeVigorIndexValue(rvi, time)
			{
				IsFinal = true,
				IsFormed = isFormed,
				IsEmpty = true,
			};
		}

		var value = new RelativeVigorIndexValue(rvi, time)
		{
			IsFinal = true,
			IsFormed = isFormed,
		};

		value.Add(rvi.Average, new DecimalIndicatorValue(rvi.Average, (decimal)Average, time)
		{
			IsFinal = true,
			IsFormed = isFormed,
		});

		value.Add(rvi.Signal, new DecimalIndicatorValue(rvi.Signal, (decimal)Signal, time)
		{
			IsFinal = true,
			IsFormed = isFormed,
		});

		return value;
	}
}

/// <summary>
/// GPU calculator for Relative Vigor Index (RVI).
/// </summary>
public class GpuRelativeVigorIndexCalculator : GpuIndicatorCalculatorBase<RelativeVigorIndex, GpuRelativeVigorIndexParams, GpuRelativeVigorIndexResult>
{
	private readonly Action<Index2D, ArrayView<GpuCandle>, ArrayView<GpuRelativeVigorIndexResult>, ArrayView<int>, ArrayView<int>, ArrayView<GpuRelativeVigorIndexParams>> _kernel;

	/// <summary>
	/// Initializes a new instance of the <see cref="GpuRelativeVigorIndexCalculator"/> class.
	/// </summary>
	/// <param name="context">ILGPU context.</param>
	/// <param name="accelerator">ILGPU accelerator.</param>
	public GpuRelativeVigorIndexCalculator(Context context, Accelerator accelerator)
		: base(context, accelerator)
	{
		_kernel = Accelerator.LoadAutoGroupedStreamKernel<Index2D, ArrayView<GpuCandle>, ArrayView<GpuRelativeVigorIndexResult>, ArrayView<int>, ArrayView<int>, ArrayView<GpuRelativeVigorIndexParams>>(RelativeVigorIndexParamsSeriesKernel);
	}

	/// <inheritdoc />
	public override GpuRelativeVigorIndexResult[][][] Calculate(GpuCandle[][] candlesSeries, GpuRelativeVigorIndexParams[] parameters)
	{
		ArgumentNullException.ThrowIfNull(candlesSeries);
		ArgumentNullException.ThrowIfNull(parameters);

		if (candlesSeries.Length == 0)
			throw new ArgumentOutOfRangeException(nameof(candlesSeries));

		if (parameters.Length == 0)
			throw new ArgumentOutOfRangeException(nameof(parameters));

		foreach (var parameter in parameters)
		{
			ArgumentOutOfRangeException.ThrowIfLessThan(parameter.AverageLength, 4, nameof(parameter.AverageLength));
			ArgumentOutOfRangeException.ThrowIfLessThan(parameter.SignalLength, 4, nameof(parameter.SignalLength));
		}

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
		using var outputBuffer = Accelerator.Allocate1D<GpuRelativeVigorIndexResult>(totalSize * parameters.Length);

		var extent = new Index2D(parameters.Length, seriesCount);
		_kernel(extent, inputBuffer.View, outputBuffer.View, offsetsBuffer.View, lengthsBuffer.View, paramsBuffer.View);
		Accelerator.Synchronize();

		var flatResults = outputBuffer.GetAsArray1D();

		var result = new GpuRelativeVigorIndexResult[seriesCount][][];
		for (var s = 0; s < seriesCount; s++)
		{
			var len = seriesLengths[s];
			result[s] = new GpuRelativeVigorIndexResult[parameters.Length][];
			for (var p = 0; p < parameters.Length; p++)
			{
				var arr = new GpuRelativeVigorIndexResult[len];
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
	/// ILGPU kernel: RVI computation for multiple series and multiple parameter sets.
	/// </summary>
	private static void RelativeVigorIndexParamsSeriesKernel(
		Index2D index,
		ArrayView<GpuCandle> flatCandles,
		ArrayView<GpuRelativeVigorIndexResult> flatResults,
		ArrayView<int> offsets,
		ArrayView<int> lengths,
		ArrayView<GpuRelativeVigorIndexParams> parameters)
	{
		var paramIdx = index.X;
		var seriesIdx = index.Y;

		var len = lengths[seriesIdx];
		if (len <= 0)
			return;

		var offset = offsets[seriesIdx];
		var param = parameters[paramIdx];

		var avgLength = param.AverageLength;
		var signalLength = param.SignalLength;
		var resultOffset = paramIdx * flatCandles.Length + offset;

		// Each thread owns a series. Accumulate in double precision so dropping old
		// samples does not progressively lose small changes in a long replay.
		double changes = 0, ranges = 0, averages = 0;
		for (var i = 0; i < len; i++)
		{
			var candle = flatCandles[offset + i];
			var change = candle.Close - candle.Open;
			var range = candle.High - candle.Low;
			changes += change;
			ranges += range;
			if (i >= avgLength)
			{
				var expired = flatCandles[offset + i - avgLength];
				changes -= expired.Close - expired.Open;
				ranges -= expired.High - expired.Low;
			}

			var result = new GpuRelativeVigorIndexResult { Time = candle.Time, Average = float.NaN, Signal = float.NaN };
			var first = i - avgLength + 1;
			if (first >= 0)
			{
				var oldest = flatCandles[offset + first];
				var up = 2 * changes - (oldest.Close - oldest.Open) - change;
				var down = 2 * ranges - (oldest.High - oldest.Low) - range;
				result.Average = (float)(down == 0 ? up / (2d * (avgLength - 1)) : up / down);

				averages += result.Average;
				if (first >= signalLength)
					averages -= flatResults[resultOffset + i - signalLength].Average;

				if (first >= signalLength - 1)
				{
					var oldestAverage = flatResults[resultOffset + i - signalLength + 1].Average;
					result.Signal = (float)((2 * averages - oldestAverage - result.Average) / (2d * (signalLength - 1)));
					result.IsFormed = 1;
				}
			}

			flatResults[resultOffset + i] = result;
		}
	}
}
