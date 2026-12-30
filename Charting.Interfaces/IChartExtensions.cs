namespace StockSharp.Charting;

using Ecng.Configuration;

using static StockSharp.Charting.IChartDrawData;

/// <summary>
/// <see cref="IChart"/> extensions.
/// </summary>
public static class IChartExtensions
{
	/// <summary>
	/// <see cref="IIndicatorProvider"/>
	/// </summary>
	public static IIndicatorProvider IndicatorProvider => ConfigManager.GetService<IIndicatorProvider>();

	/// <summary>
	/// <see cref="IIndicatorProvider"/>
	/// </summary>
	public static IIndicatorProvider TryIndicatorProvider => ConfigManager.TryGetService<IIndicatorProvider>();

	/// <summary>
	/// <see cref="IChartIndicatorPainterProvider"/>
	/// </summary>
	public static IChartIndicatorPainterProvider IndicatorPainterProvider => ConfigManager.GetService<IChartIndicatorPainterProvider>();

	/// <summary>
	/// <see cref="IIndicatorProvider"/>
	/// </summary>
	public static IChartIndicatorPainterProvider TryIndicatorPainterProvider => ConfigManager.TryGetService<IChartIndicatorPainterProvider>();

	/// <summary>
	/// Fill <see cref="IChart.IndicatorTypes"/> using <see cref="IIndicatorProvider"/>.
	/// </summary>
	/// <param name="chart">Chart.</param>
	public static void FillIndicators(this IChart chart)
	{
		if (chart == null)
			throw new ArgumentNullException(nameof(chart));

		chart.IndicatorTypes.Clear();
		chart.IndicatorTypes.AddRange(IndicatorProvider.All.ExcludeObsolete());
	}

	/// <summary>
	/// The primary title for the X-axis.
	/// </summary>
	public const string DefaultXAxisId = "X";

	/// <summary>
	/// The primary title for the Y-axis.
	/// </summary>
	public const string DefaultYAxisId = "Y";

	/// <summary>
	/// Whether this axis can be removed from chart area.
	/// </summary>
	public static bool IsDefault(this IChartAxis axis)
		=> axis.Id == DefaultXAxisId || axis.Id == DefaultYAxisId;

	/// <summary>
	/// Validate the manual numeric range configured for the axis.
	/// </summary>
	/// <param name="axis">Chart axis.</param>
	/// <exception cref="ArgumentNullException"><paramref name="axis"/> is <see langword="null"/>.</exception>
	/// <exception cref="InvalidOperationException">A supported fixed range has incomplete or unordered bounds.</exception>
	public static void ValidateManualRange(this IChartAxis axis)
	{
		ArgumentNullException.ThrowIfNull(axis);

		if (axis.AutoRange || axis is not IChartManualRangeAxis manualRangeAxis)
			return;

		if (manualRangeAxis.MinValue.HasValue != manualRangeAxis.MaxValue.HasValue)
			throw new InvalidOperationException($"Chart axis '{axis.Id}' must define both manual range bounds or neither bound.");

		if (manualRangeAxis.MinValue is { } minimum && manualRangeAxis.MaxValue is { } maximum && maximum <= minimum)
			throw new InvalidOperationException($"Chart axis '{axis.Id}' manual range maximum must be greater than its minimum.");
	}

	/// <summary>
	/// Put the chart data.
	/// </summary>
	/// <param name="item"><see cref="IChartDrawData.IChartDrawDataItem"/> instance.</param>
	/// <param name="element">The chart element.</param>
	/// <param name="value">The chart value.</param>
	/// <returns><see cref="IChartDrawData.IChartDrawDataItem"/> instance.</returns>
	public static IChartDrawDataItem Add(this IChartDrawDataItem item, IChartElement element, object value)
	{
		switch (element)
		{
			case null:
				throw new ArgumentNullException(nameof(element));
			case IChartCandleElement candleElem:
				return item.Add(candleElem, (ICandleMessage)value);
			case IChartIndicatorElement indElem:
				return item.Add(indElem, (IIndicatorValue)value);
			case IChartOrderElement orderElem:
			{
				var order = (Order)value;
				return item.Add(orderElem, order, order?.State != OrderStates.Failed ? null : LocalizedStrings.Failed);
			}
			case IChartTradeElement tradeElem:
				return item.Add(tradeElem, (MyTrade)value);
			//case ChartActiveOrdersElement activeEleme:
			//	return Add(activeEleme, (ChartActiveOrderInfo)value);
			case IChartLineElement lineElem:
				return value switch
				{
					null => throw new ArgumentNullException(nameof(value)),
					double d => item.Add(lineElem, d),
					decimal d => item.Add(lineElem, (double)d),
					ValueTuple<double, double> t => item.Add(lineElem, t.Item1, t.Item2),
					_ => throw new ArgumentException(LocalizedStrings.UnsupportedType.Put(value.GetType().Name)),
				};
			case IChartBandElement belem:
				return value switch
				{
					null => throw new ArgumentNullException(nameof(value)),
					double d => item.Add(belem, d, 0),
					decimal d => item.Add(belem, d),
					ValueTuple<double, double> t => item.Add(belem, t.Item1, t.Item2),
					_ => throw new ArgumentException(LocalizedStrings.UnsupportedType.Put(value.GetType().Name)),
				};
			default:
				throw new ArgumentException(LocalizedStrings.UnsupportedType.Put(element));
		}
	}

	/// <summary>
	/// Put the candle data.
	/// </summary>
	/// <param name="item"><see cref="IChartDrawData.IChartDrawDataItem"/> instance.</param>
	/// <param name="element">The chart element representing a candle.</param>
	/// <param name="candle">The candle data.</param>
	/// <returns><see cref="IChartDrawData.IChartDrawDataItem"/> instance.</returns>
	public static IChartDrawDataItem Add(this IChartDrawDataItem item, IChartCandleElement element, ICandleMessage candle)
	{
		if (candle == null)
		{
			//throw new ArgumentNullException(nameof(candle));
			return item;
		}

		return item.Add(element, candle, candle.OpenPrice, candle.HighPrice, candle.LowPrice, candle.ClosePrice, candle.PriceLevels?.ToArray(), candle.State);
	}

	/// <summary>
	/// Put the candle data.
	/// </summary>
	/// <param name="item"><see cref="IChartDrawDataItem"/> instance.</param>
	/// <param name="element">The chart element representing a candle.</param>
	/// <param name="candle">Candle.</param>
	/// <param name="openPrice">Opening price.</param>
	/// <param name="highPrice">Highest price.</param>
	/// <param name="lowPrice">Lowest price.</param>
	/// <param name="closePrice">Closing price.</param>
	/// <param name="priceLevels">Price levels.</param>
	/// <param name="state">Candle state.</param>
	/// <returns><see cref="IChartDrawDataItem"/> instance.</returns>
	public static IChartDrawDataItem Add(this IChartDrawDataItem item, IChartCandleElement element, ICandleMessage candle, decimal openPrice, decimal highPrice, decimal lowPrice, decimal closePrice, CandlePriceLevel[] priceLevels, CandleStates state)
	{
		if (candle == null)
		{
			//throw new ArgumentNullException(nameof(candle));
			return item;
		}

		return item.Add(element, candle.DataType, candle.SecurityId, openPrice, highPrice, lowPrice, closePrice, candle.TotalVolume, priceLevels, state);
	}

	/// <summary>
	/// Put the candle data with an explicit total volume.
	/// </summary>
	/// <param name="item"><see cref="IChartDrawDataItem"/> instance.</param>
	/// <param name="element">The chart element representing a candle.</param>
	/// <param name="candle">Candle.</param>
	/// <param name="openPrice">Opening price.</param>
	/// <param name="highPrice">Highest price.</param>
	/// <param name="lowPrice">Lowest price.</param>
	/// <param name="closePrice">Closing price.</param>
	/// <param name="totalVolume">Total candle volume.</param>
	/// <param name="priceLevels">Price levels.</param>
	/// <param name="state">Candle state.</param>
	/// <returns><see cref="IChartDrawDataItem"/> instance.</returns>
	public static IChartDrawDataItem Add(this IChartDrawDataItem item, IChartCandleElement element, ICandleMessage candle, decimal openPrice, decimal highPrice, decimal lowPrice, decimal closePrice, decimal totalVolume, CandlePriceLevel[] priceLevels, CandleStates state)
	{
		if (candle == null)
			return item;

		return item.Add(element, candle.DataType, candle.SecurityId, openPrice, highPrice, lowPrice, closePrice, totalVolume, priceLevels, state);
	}

	/// <summary>
	/// Put the candle data.
	/// </summary>
	/// <param name="item"><see cref="IChartDrawDataItem"/> instance.</param>
	/// <param name="element">The chart element representing a candle.</param>
	/// <param name="dataType"><see cref="DataType"/>.</param>
	/// <param name="secId"><see cref="SecurityId"/>.</param>
	/// <param name="openPrice">Opening price.</param>
	/// <param name="highPrice">Highest price.</param>
	/// <param name="lowPrice">Lowest price.</param>
	/// <param name="closePrice">Closing price.</param>
	/// <param name="totalVolume">Total candle volume.</param>
	/// <param name="priceLevels">Price levels.</param>
	/// <param name="state">Candle state.</param>
	/// <returns><see cref="IChartDrawDataItem"/> instance.</returns>
	public static IChartDrawDataItem Add(this IChartDrawDataItem item, IChartCandleElement element, DataType dataType, SecurityId secId, decimal openPrice, decimal highPrice, decimal lowPrice, decimal closePrice, decimal totalVolume, CandlePriceLevel[] priceLevels, CandleStates state)
		=> item.Add(element, new ChartCandleDrawData(dataType, secId, openPrice, highPrice, lowPrice, closePrice, totalVolume, priceLevels, state));

	/// <summary>
	/// Put the candle data.
	/// </summary>
	/// <param name="item"><see cref="IChartDrawDataItem"/> instance.</param>
	/// <param name="element">The chart element representing a candle.</param>
	/// <param name="data">Candle data.</param>
	/// <returns><see cref="IChartDrawDataItem"/> instance.</returns>
	public static IChartDrawDataItem Add(this IChartDrawDataItem item, IChartCandleElement element, ChartCandleDrawData data)
	{
		ArgumentNullException.ThrowIfNull(item);

		if (item is IChartCandleDrawDataItem completeItem)
			return completeItem.Add(element, data);

		return item.Add(element, data.DataType, data.SecurityId, data.OpenPrice, data.HighPrice, data.LowPrice, data.ClosePrice, data.PriceLevels, data.State);
	}

	/// <summary>
	/// Put the order data.
	/// </summary>
	/// <param name="item"><see cref="IChartDrawDataItem"/> instance.</param>
	/// <param name="element">The chart element representing orders.</param>
	/// <param name="order">The order value.</param>
	/// <param name="errorMessage">Error registering/cancelling order.</param>
	/// <returns><see cref="IChartDrawDataItem"/> instance.</returns>
	public static IChartDrawDataItem Add(this IChartDrawDataItem item, IChartOrderElement element, Order order, string errorMessage = null)
	{
		if (order == null)
			return item;
		//	throw new ArgumentNullException(nameof(order));

		if (errorMessage.IsEmpty() && order.State == OrderStates.Failed)
			errorMessage = LocalizedStrings.Failed;

		var price = order.GetDisplayPrice();
		return price is null ? item : item.Add(element, order.TransactionId, null, order.Side, price.Value, order.Volume, errorMessage, order.State, order.Balance);
	}

	/// <summary>
	/// Put the order data.
	/// </summary>
	/// <param name="item"><see cref="IChartDrawDataItem"/> instance.</param>
	/// <param name="element">The chart element representing trades.</param>
	/// <param name="trade">The trade value.</param>
	/// <returns><see cref="IChartDrawData.IChartDrawDataItem"/> instance.</returns>
	public static IChartDrawDataItem Add(this IChartDrawDataItem item, IChartTradeElement element, MyTrade trade)
	{
		if (trade == null)
			return item;
		//	throw new ArgumentNullException(nameof(trade));

		var tick = trade.Trade;
		return item.Add(element, tick.Id ?? default, tick.StringId, trade.Order.Side, tick.Price, tick.Volume);
	}

	/// <summary>
	/// To use automatic range for the X-axis.
	/// </summary>
	/// <param name="area"><see cref="IChartArea"/></param>
	/// <returns>To use automatic range for the X-axis.</returns>
	public static bool GetAutoRange(this IChartArea area)
		=> area.XAxises.All(a => a.AutoRange);

	/// <summary>
	/// To use automatic range for the X-axis.
	/// </summary>
	/// <param name="area"><see cref="IChartArea"/></param>
	/// <param name="value">To use automatic range for the X-axis.</param>
	public static void SetAutoRange(this IChartArea area, bool value)
		=> area.XAxises.ForEach(a => a.AutoRange = value);

	/// <summary>
	/// The chart on which the element is drawn.
	/// </summary>
	/// <param name="elem"><see cref="IChartElement"/></param>
	/// <returns>The chart on which the element is drawn.</returns>
	public static IChart TryGetChart(this IChartElement elem)
		=> elem.CheckOnNull(nameof(elem)).ChartArea?.Chart;

	/// <summary>
	/// X axis this element currently attached to.
	/// </summary>
	/// <param name="elem"><see cref="IChartElement"/></param>
	/// <returns>X axis this element currently attached to.</returns>
	public static IChartAxis TryGetXAxis(this IChartElement elem)
		=> elem.CheckOnNull(nameof(elem)).ChartArea?.XAxises.FirstOrDefault(xa => xa.Id == elem.XAxisId);

	/// <summary>
	/// Y axis this element currently attached to.
	/// </summary>
	/// <param name="elem"><see cref="IChartElement"/></param>
	/// <returns>Y axis this element currently attached to.</returns>
	public static IChartAxis TryGetYAxis(this IChartElement elem)
		=> elem.CheckOnNull(nameof(elem)).ChartArea?.YAxises.FirstOrDefault(xa => xa.Id == elem.YAxisId);

	/// <summary>
	/// Get all elements.
	/// </summary>
	/// <param name="chart"><see cref="IChart"/></param>
	/// <returns>Chart elements.</returns>
	public static IEnumerable<IChartElement> GetElements(this IChart chart)
		=> chart.CheckOnNull(nameof(chart)).Areas.SelectMany(a => a.Elements);

	/// <summary>
	/// Get all elements.
	/// </summary>
	/// <typeparam name="T"><see cref="IChartElement"/> type.</typeparam>
	/// <param name="chart"><see cref="IChart"/></param>
	/// <returns>Chart elements.</returns>
	public static IEnumerable<T> GetElements<T>(this IChart chart)
		where T : IChartElement
		=> chart.GetElements().OfType<T>();

	/// <summary>
	/// To remove all areas from the chart.
	/// </summary>
	/// <param name="chart"><see cref="IChart"/></param>
	public static void ClearAreas(this IChart chart)
	{
		if (chart is null)
			throw new ArgumentNullException(nameof(chart));

		chart.Reset(chart.GetElements());

		foreach (var area in chart.Areas.ToArray())
			chart.RemoveArea(area);
	}
}
