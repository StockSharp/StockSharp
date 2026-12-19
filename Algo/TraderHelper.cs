namespace StockSharp.Algo;

using System.IO.Compression;

using Ecng.Compilation;
using Ecng.Compilation.Expressions;
using Ecng.IO;
using Ecng.IO.Compression;

using StockSharp.Algo.Indicators;
using StockSharp.Algo.PnL;
using StockSharp.Algo.Storages.Csv;

/// <summary>
/// The auxiliary class for provision of various algorithmic functionalities.
/// </summary>
public static partial class TraderHelper
{
	/// <summary>
	/// To calculate the current price by the instrument depending on the order direction.
	/// </summary>
	/// <param name="security">The instrument used for the current price calculation.</param>
	/// <param name="provider">The market data provider.</param>
	/// <param name="direction">Order side.</param>
	/// <returns>The current price. If information in order book is insufficient, then <see langword="null" /> will be returned.</returns>
	public static decimal? GetCurrentPrice(this Security security, IMarketDataProvider provider, Sides? direction = null)
	{
		if (provider == null)
			throw new ArgumentNullException(nameof(provider));

		decimal? currentPrice = null;

		if (direction != null)
		{
			currentPrice = (decimal?)provider.GetSecurityValue(security,
				direction == Sides.Buy ? Level1Fields.BestAskPrice : Level1Fields.BestBidPrice);
		}

		currentPrice ??= (decimal?)provider.GetSecurityValue(security, Level1Fields.LastTradePrice);

		return currentPrice;
	}

	/// <summary>
	/// To use shifting for price, depending on direction <paramref name="side" />.
	/// </summary>
	/// <param name="price">Price.</param>
	/// <param name="side">The order direction, used as shift direction (for buy the shift is added, for sell - subtracted).</param>
	/// <param name="offset">Price shift.</param>
	/// <param name="security">Security.</param>
	/// <returns>New price.</returns>
	public static decimal ApplyOffset(this decimal price, Sides side, Unit offset, Security security)
	{
		return security.ShrinkPrice((decimal)(side == Sides.Buy ? price + offset : price - offset));
	}

	/// <summary>
	/// To cut the price for the order, to make it multiple of the minimal step, also to limit number of decimal places.
	/// </summary>
	/// <param name="order">The order for which the price will be cut <see cref="Order.Price"/>.</param>
	/// <param name="rule">The price rounding rule.</param>
	public static void ShrinkPrice(this Order order, ShrinkRules rule = ShrinkRules.Auto)
	{
		if (order is null)
			throw new ArgumentNullException(nameof(order));

		order.Price = order.Security.ShrinkPrice(order.Price, rule);
	}

	/// <summary>
	/// To cut the price, to make it multiple of minimal step, also to limit number of signs after the comma.
	/// </summary>
	/// <param name="security">The instrument from which the <see cref="Security.PriceStep"/> and <see cref="Security.Decimals"/> values are taken.</param>
	/// <param name="price">The price to be made multiple.</param>
	/// <param name="rule">The price rounding rule.</param>
	/// <returns>The multiple price.</returns>
	public static decimal ShrinkPrice(this Security security, decimal price, ShrinkRules rule = ShrinkRules.Auto)
	{
		if (security is null)
			throw new ArgumentNullException(nameof(security));

		return price.ShrinkPrice(security.PriceStep, security.Decimals, rule);
	}

	/// <summary>
	/// To get the position on own trade.
	/// </summary>
	/// <param name="trade">Own trade, used for position calculation. At buy the trade volume <see cref="ITickTradeMessage.Volume"/> is taken with positive sign, at sell - with negative.</param>
	/// <returns>Position.</returns>
	public static decimal GetPosition(this MyTrade trade)
	{
		if (trade == null)
			throw new ArgumentNullException(nameof(trade));

		var position = trade.Trade.Volume;

		if (trade.Order.Side == Sides.Sell)
			position *= -1;

		return position;
	}

	/// <summary>
	/// To calculate profit-loss based on the portfolio.
	/// </summary>
	/// <param name="portfolio">The portfolio, for which the profit-loss shall be calculated.</param>
	/// <returns>Profit-loss.</returns>
	public static decimal? GetPnL(this Portfolio portfolio)
	{
		if (portfolio == null)
			throw new ArgumentNullException(nameof(portfolio));

		return portfolio.CurrentValue - portfolio.BeginValue;
	}

	/// <summary>
	/// To check, whether the time is traded (has the session started, ended, is there a clearing).
	/// </summary>
	/// <param name="board">Board info.</param>
	/// <param name="time">The passed time to be checked.</param>
	/// <returns><see langword="true" />, if time is traded, otherwise, not traded.</returns>
	public static bool IsTradeTime(this ExchangeBoard board, DateTime time)
	{
		return board.ToMessage().IsWorkingTime(time, out _, out _);
	}

	/// <summary>
	/// To check, whether the time is traded (has the session started, ended, is there a clearing).
	/// </summary>
	/// <param name="board">Board info.</param>
	/// <param name="time">The passed time to be checked.</param>
	/// <param name="isWorkingDay"><see langword="true" />, if the date is traded, otherwise, is not traded.</param>
	/// <param name="period">Current working time period.</param>
	/// <returns><see langword="true" />, if time is traded, otherwise, not traded.</returns>
	public static bool IsTradeTime(this ExchangeBoard board, DateTime time, out bool? isWorkingDay, out WorkingTimePeriod period)
	{
		return board.ToMessage().IsWorkingTime(time, out isWorkingDay, out period);
	}

	/// <summary>
	/// To get the order direction for the position.
	/// </summary>
	/// <param name="position">The position value.</param>
	/// <returns>Order side.</returns>
	/// <remarks>
	/// A positive value equals <see cref="Sides.Buy"/>, a negative - <see cref="Sides.Sell"/>, zero - <see langword="null" />.
	/// </remarks>
	public static Sides? GetDirection(this Position position)
	{
		if (position == null)
			throw new ArgumentNullException(nameof(position));

		return position.CurrentValue?.GetDirection();
	}

	/// <summary>
	/// To get the order direction for the position.
	/// </summary>
	/// <param name="position">The position value.</param>
	/// <returns>Order side.</returns>
	/// <remarks>
	/// A positive value equals <see cref="Sides.Buy"/>, a negative - <see cref="Sides.Sell"/>, zero - <see langword="null" />.
	/// </remarks>
	public static Sides? GetDirection(this decimal position)
	{
		if (position == 0)
			return null;

		return position > 0 ? Sides.Buy : Sides.Sell;
	}

	/// <summary>
	/// Cancel orders by filter.
	/// </summary>
	/// <param name="connector">The connection of interaction with trade systems.</param>
	/// <param name="orders">The group of orders, from which the required orders shall be found and cancelled.</param>
	/// <param name="isStopOrder"><see langword="true" />, if cancel only a stop orders, <see langword="false" /> - if regular orders, <see langword="null" /> - both.</param>
	/// <param name="portfolio">Portfolio. If the value is equal to <see langword="null" />, then the portfolio does not match the orders cancel filter.</param>
	/// <param name="side">Order side. If the value is <see langword="null" />, the direction does not use.</param>
	/// <param name="board">Trading board. If the value is equal to <see langword="null" />, then the board does not match the orders cancel filter.</param>
	/// <param name="security">Instrument. If the value is equal to <see langword="null" />, then the instrument does not match the orders cancel filter.</param>
	/// <param name="securityType">Security type. If the value is <see langword="null" />, the type does not use.</param>
	public static void CancelOrders(this IConnector connector, IEnumerable<Order> orders, bool? isStopOrder = null, Portfolio portfolio = null, Sides? side = null, ExchangeBoard board = null, Security security = null, SecurityTypes? securityType = null)
	{
		if (connector == null)
			throw new ArgumentNullException(nameof(connector));

		if (orders == null)
			throw new ArgumentNullException(nameof(orders));

		orders = orders
			.Where(order => !order.State.IsFinal())
			.Where(order => isStopOrder == null || (order.Type == OrderTypes.Conditional) == isStopOrder.Value)
			.Where(order => portfolio == null || (order.Portfolio == portfolio))
			.Where(order => side == null || order.Side == side.Value)
			.Where(order => board == null || order.Security.Board == board)
			.Where(order => security == null || order.Security == security)
			.Where(order => securityType == null || order.Security.Type == securityType.Value)
			;

		orders.ForEach(connector.CancelOrder);
	}

	/// <summary>
	/// To check whether specified instrument is used now.
	/// </summary>
	/// <param name="basketSecurity">Instruments basket.</param>
	/// <param name="securityProvider">The provider of information about instruments.</param>
	/// <param name="security">The instrument that should be checked.</param>
	/// <returns><see langword="true" />, if specified instrument is used now, otherwise <see langword="false" />.</returns>
	[Obsolete("Use ContainsAsync method instead.")]
	public static bool Contains(this BasketSecurity basketSecurity, ISecurityProvider securityProvider, Security security)
		=> AsyncHelper.Run(() => basketSecurity.ContainsAsync(securityProvider, security, default));

	/// <summary>
	/// To check whether specified instrument is used now.
	/// </summary>
	/// <param name="basketSecurity">Instruments basket.</param>
	/// <param name="securityProvider">The provider of information about instruments.</param>
	/// <param name="security">The instrument that should be checked.</param>
	/// <param name="cancellationToken"><see cref="CancellationToken"/></param>
	/// <returns><see langword="true" />, if specified instrument is used now, otherwise <see langword="false" />.</returns>
	public static async ValueTask<bool> ContainsAsync(this BasketSecurity basketSecurity, ISecurityProvider securityProvider, Security security, CancellationToken cancellationToken)
	{
		if (securityProvider is null)
			return false;

		foreach (var innerSecurity in await basketSecurity.GetInnerSecuritiesAsync(securityProvider, cancellationToken))
		{
			if (innerSecurity is BasketSecurity basket
				? await basket.ContainsAsync(securityProvider, security, cancellationToken)
				: innerSecurity == security)
				return true;
		}

		return false;
	}

	/// <summary>
	/// Find inner security instances.
	/// </summary>
	/// <param name="security">Instruments basket.</param>
	/// <param name="securityProvider">The provider of information about instruments.</param>
	/// <returns>Instruments, from which this basket is created.</returns>
	[Obsolete("Use GetInnerSecuritiesAsync method instead.")]
	public static IEnumerable<Security> GetInnerSecurities(this BasketSecurity security, ISecurityProvider securityProvider)
		=> AsyncHelper.Run(() => security.GetInnerSecuritiesAsync(securityProvider, default));

	/// <summary>
	/// Find inner security instances.
	/// </summary>
	/// <param name="security">Instruments basket.</param>
	/// <param name="securityProvider">The provider of information about instruments.</param>
	/// <param name="cancellationToken"><see cref="CancellationToken"/></param>
	/// <returns>Instruments, from which this basket is created.</returns>
	public static async ValueTask<Security[]> GetInnerSecuritiesAsync(this BasketSecurity security, ISecurityProvider securityProvider, CancellationToken cancellationToken)
	{
		if (security == null)
			throw new ArgumentNullException(nameof(security));

		if (securityProvider == null)
			throw new ArgumentNullException(nameof(securityProvider));

		var inner = new List<Security>();

		foreach (var id in security.InnerSecurityIds)
		{
			inner.Add(await securityProvider.LookupByIdAsync(id, cancellationToken)
				?? throw new InvalidOperationException(LocalizedStrings.SecurityNoFound.Put(id)));
		}

		return [.. inner];
	}

	/// <summary>
	/// To filter orders for the given instrument.
	/// </summary>
	/// <param name="orders">All orders, in which the required shall be searched for.</param>
	/// <param name="security">The instrument, for which the orders shall be filtered.</param>
	/// <returns>Filtered orders.</returns>
	public static IEnumerable<Order> Filter(this IEnumerable<Order> orders, Security security)
	{
		if (orders == null)
			throw new ArgumentNullException(nameof(orders));

		if (security == null)
			throw new ArgumentNullException(nameof(security));

		var basket = security as BasketSecurity;
		return basket?.InnerSecurityIds.SelectMany(id => orders.Where(o => o.Security.ToSecurityId() == id)) ?? orders.Where(o => o.Security == security);
	}

	/// <summary>
	/// To filter positions for the given instrument.
	/// </summary>
	/// <param name="positions">All positions, in which the required shall be searched for.</param>
	/// <param name="security">The instrument, for which positions shall be filtered.</param>
	/// <returns>Filtered positions.</returns>
	public static IEnumerable<Position> Filter(this IEnumerable<Position> positions, Security security)
	{
		if (positions == null)
			throw new ArgumentNullException(nameof(positions));

		if (security == null)
			throw new ArgumentNullException(nameof(security));

		var basket = security as BasketSecurity;
		return basket?.InnerSecurityIds.SelectMany(id => positions.Where(o => o.Security.ToSecurityId() == id)) ?? positions.Where(p => p.Security == security);
	}

	/// <summary>
	/// To filter own trades for the given instrument.
	/// </summary>
	/// <param name="myTrades">All own trades, in which the required shall be looked for.</param>
	/// <param name="security">The instrument, on which the trades shall be found.</param>
	/// <returns>Filtered trades.</returns>
	public static IEnumerable<MyTrade> Filter(this IEnumerable<MyTrade> myTrades, Security security)
	{
		if (myTrades == null)
			throw new ArgumentNullException(nameof(myTrades));

		if (security == null)
			throw new ArgumentNullException(nameof(security));

		var basket = security as BasketSecurity;
		return basket?.InnerSecurityIds.SelectMany(id => myTrades.Where(t => t.Order.Security.ToSecurityId() == id)) ?? myTrades.Where(t => t.Order.Security == security);
	}

	/// <summary>
	/// To create the search criteria <see cref="Security"/> from <see cref="SecurityLookupMessage"/>.
	/// </summary>
	/// <param name="connector">Connection to the trading system.</param>
	/// <param name="criteria">The criterion which fields will be used as a filter.</param>
	/// <param name="exchangeInfoProvider">Exchanges and trading boards provider.</param>
	/// <returns>Search criterion.</returns>
	public static Security GetSecurityCriteria(this Connector connector, SecurityLookupMessage criteria, IExchangeInfoProvider exchangeInfoProvider)
	{
		if (connector == null)
			throw new ArgumentNullException(nameof(connector));

		if (criteria == null)
			throw new ArgumentNullException(nameof(criteria));

		if (exchangeInfoProvider == null)
			throw new ArgumentNullException(nameof(exchangeInfoProvider));

		var stocksharpId = criteria.SecurityId.SecurityCode.IsEmpty() || criteria.SecurityId.BoardCode.IsEmpty()
			? string.Empty
			: connector.SecurityIdGenerator.GenerateId(criteria.SecurityId.SecurityCode, criteria.SecurityId.BoardCode);

		var secCriteria = new Security { Id = stocksharpId };
		secCriteria.ApplyChanges(criteria, exchangeInfoProvider);
		return secCriteria;
	}

	/// <summary>
	/// To get real expiration instruments for base part of the code.
	/// </summary>
	/// <param name="baseCode">The base part of the instrument code.</param>
	/// <param name="from">The start of the expiration range.</param>
	/// <param name="to">The end of the expiration range.</param>
	/// <param name="getSecurity">The function to get instrument by the code.</param>
	/// <param name="throwIfNotExists">To generate exception, if some of instruments are not available.</param>
	/// <returns>Expiration instruments.</returns>
	public static IEnumerable<Security> GetFortsJumps(this string baseCode, DateTime from, DateTime to, Func<string, Security> getSecurity, bool throwIfNotExists = true)
	{
		if (baseCode.IsEmpty())
			throw new ArgumentNullException(nameof(baseCode));

		if (from > to)
			throw new InvalidOperationException(LocalizedStrings.StartCannotBeMoreEnd.Put(from, to));

		if (getSecurity == null)
			throw new ArgumentNullException(nameof(getSecurity));

		foreach (var code in FortsJumpCodes(baseCode, from, to))
		{
			var security = getSecurity(code);

			if (security == null)
			{
				if (throwIfNotExists)
					throw new InvalidOperationException(LocalizedStrings.SecurityNoFound.Put(code));

				continue;
			}

			yield return security;
		}
	}

	private static IEnumerable<string> FortsJumpCodes(string baseCode, DateTime from, DateTime to)
	{
		for (var year = from.Year; year <= to.Year; year++)
		{
			var monthFrom = year == from.Year ? from.Month : 1;
			var monthTo = year == to.Year ? to.Month : 12;

			for (var month = monthFrom; month <= monthTo; month++)
			{
				char monthCode;

				switch (month)
				{
					case 3:
						monthCode = 'H';
						break;
					case 6:
						monthCode = 'M';
						break;
					case 9:
						monthCode = 'U';
						break;
					case 12:
						monthCode = 'Z';
						break;
					default:
						continue;
				}

				var yearStr = year.To<string>();

				yield return baseCode + monthCode + yearStr.Substring(yearStr.Length - 1, 1);
			}
		}
	}

	/// <summary>
	/// To get real expiration instruments for the continuous instrument.
	/// </summary>
	/// <param name="continuousSecurity">Continuous security.</param>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <param name="baseCode">The base part of the instrument code.</param>
	/// <param name="from">The start of the expiration range.</param>
	/// <param name="to">The end of the expiration range.</param>
	/// <param name="throwIfNotExists">To generate exception, if some of instruments for passed <paramref name="continuousSecurity" /> are not available.</param>
	/// <returns>Expiration instruments.</returns>
	[Obsolete("Use GetFortsJumpsAsync method instead.")]
	public static IEnumerable<Security> GetFortsJumps(this ExpirationContinuousSecurity continuousSecurity, ISecurityProvider provider, string baseCode, DateTime from, DateTime to, bool throwIfNotExists = true)
		=> AsyncHelper.Run(() => continuousSecurity.GetFortsJumpsAsync(provider, baseCode, from, to, throwIfNotExists, default));

	/// <summary>
	/// To get real expiration instruments for the continuous instrument.
	/// </summary>
	/// <param name="continuousSecurity">Continuous security.</param>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <param name="baseCode">The base part of the instrument code.</param>
	/// <param name="from">The start of the expiration range.</param>
	/// <param name="to">The end of the expiration range.</param>
	/// <param name="throwIfNotExists">To generate exception, if some of instruments for passed <paramref name="continuousSecurity" /> are not available.</param>
	/// <param name="cancellationToken"><see cref="CancellationToken"/></param>
	/// <returns>Expiration instruments.</returns>
	public static async ValueTask<Security[]> GetFortsJumpsAsync(this ExpirationContinuousSecurity continuousSecurity, ISecurityProvider provider, string baseCode, DateTime from, DateTime to, bool throwIfNotExists, CancellationToken cancellationToken)
	{
		if (continuousSecurity == null)
			throw new ArgumentNullException(nameof(continuousSecurity));

		if (provider == null)
			throw new ArgumentNullException(nameof(provider));

		if (baseCode.IsEmpty())
			throw new ArgumentNullException(nameof(baseCode));

		if (from > to)
			throw new InvalidOperationException(LocalizedStrings.StartCannotBeMoreEnd.Put(from, to));

		var securities = new List<Security>();

		foreach (var code in FortsJumpCodes(baseCode, from, to))
		{
			var security = await provider
				.LookupByCodeAsync(code)
				.FirstOrDefaultAsync(s => s.Code.EqualsIgnoreCase(code), cancellationToken);

			if (security == null)
			{
				if (throwIfNotExists)
					throw new InvalidOperationException(LocalizedStrings.SecurityNoFound.Put(code));

				continue;
			}

			securities.Add(security);
		}

		return [.. securities];
	}

	/// <summary>
	/// To fill transitions <see cref="ExpirationContinuousSecurity.ExpirationJumps"/>.
	/// </summary>
	/// <param name="continuousSecurity">Continuous security.</param>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <param name="baseCode">The base part of the instrument code.</param>
	/// <param name="from">The start of the expiration range.</param>
	/// <param name="to">The end of the expiration range.</param>
	[Obsolete("Use FillFortsJumpsAsync method instead.")]
	public static void FillFortsJumps(this ExpirationContinuousSecurity continuousSecurity, ISecurityProvider provider, string baseCode, DateTime from, DateTime to)
		=> AsyncHelper.Run(() => continuousSecurity.FillFortsJumpsAsync(provider, baseCode, from, to, default));

	/// <summary>
	/// To fill transitions <see cref="ExpirationContinuousSecurity.ExpirationJumps"/>.
	/// </summary>
	/// <param name="continuousSecurity">Continuous security.</param>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <param name="baseCode">The base part of the instrument code.</param>
	/// <param name="from">The start of the expiration range.</param>
	/// <param name="to">The end of the expiration range.</param>
	/// <param name="cancellationToken"><see cref="CancellationToken"/></param>
	/// <returns><see cref="ValueTask"/></returns>
	public static async ValueTask FillFortsJumpsAsync(this ExpirationContinuousSecurity continuousSecurity, ISecurityProvider provider, string baseCode, DateTime from, DateTime to, CancellationToken cancellationToken)
	{
		var securities = await continuousSecurity.GetFortsJumpsAsync(provider, baseCode, from, to, true, cancellationToken);

		foreach (var security in securities)
		{
			var expDate = security.ExpiryDate ?? throw new InvalidOperationException(LocalizedStrings.NoExpirationDate.Put(security.Id));

			continuousSecurity.ExpirationJumps.Add(security.ToSecurityId(), expDate);
		}
	}

	/// <summary>
	/// Write order info to the log.
	/// </summary>
	/// <param name="receiver">Logs receiver.</param>
	/// <param name="order">Order.</param>
	/// <param name="operation">Order action name.</param>
	/// <param name="getAdditionalInfo">Extended order info.</param>
	public static void AddOrderInfoLog(this ILogReceiver receiver, Order order, string operation, Func<string> getAdditionalInfo = null)
	{
		receiver.AddOrderLog(LogLevels.Info, order, operation, getAdditionalInfo);
	}

	/// <summary>
	/// Write order error to the log.
	/// </summary>
	/// <param name="receiver">Logs receiver.</param>
	/// <param name="order">Order.</param>
	/// <param name="operation">Order action name.</param>
	/// <param name="getAdditionalInfo">Extended order info.</param>
	public static void AddOrderErrorLog(this ILogReceiver receiver, Order order, string operation, Func<string> getAdditionalInfo = null)
	{
		receiver.AddOrderLog(LogLevels.Error, order, operation, getAdditionalInfo);
	}

	private static void AddOrderLog(this ILogReceiver receiver, LogLevels type, Order order, string operation, Func<string> getAdditionalInfo)
	{
		if (receiver == null)
			throw new ArgumentNullException(nameof(receiver));

		if (order == null)
			throw new ArgumentNullException(nameof(order));

		var orderDescription = order.ToString();
		var additionalInfo = getAdditionalInfo == null ? string.Empty : getAdditionalInfo();

		receiver.AddLog(new LogMessage(receiver, receiver.CurrentTime, type, () => "{0}: {1} {2}".Put(operation, orderDescription, additionalInfo)));
	}

	/// <summary>
	/// Lookup securities by criteria <paramref name="criteria" />.
	/// </summary>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <param name="criteria">The instrument whose fields will be used as a filter.</param>
	/// <returns>Found instruments.</returns>
	[Obsolete("Use LookupAsync method instead.")]
	public static IEnumerable<Security> Lookup(this ISecurityProvider provider, Security criteria)
	{
		if (provider == null)
			throw new ArgumentNullException(nameof(provider));

		return provider.Lookup(criteria.ToLookupMessage());
	}

	/// <summary>
	/// Lookup securities by criteria <paramref name="criteria" />.
	/// </summary>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <param name="criteria">The instrument whose fields will be used as a filter.</param>
	/// <returns>Found instruments.</returns>
	public static IAsyncEnumerable<Security> LookupAsync(this ISecurityProvider provider, Security criteria)
	{
		if (provider == null)
			throw new ArgumentNullException(nameof(provider));

		return provider.LookupAsync(criteria.ToLookupMessage());
	}

	/// <summary>
	/// To get the instrument by the system identifier.
	/// </summary>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <param name="nativeIdStorageProvider">Security native identifier storage provider.</param>
	/// <param name="storageName">Storage name.</param>
	/// <param name="nativeId">Native (internal) trading system security id.</param>
	/// <param name="cancellationToken"><see cref="CancellationToken"/></param>
	/// <returns>The got instrument. If there is no instrument by given criteria, <see langword="null" /> is returned.</returns>
	public static async ValueTask<Security> LookupByNativeIdAsync(this ISecurityProvider provider, INativeIdStorageProvider nativeIdStorageProvider, string storageName, object nativeId, CancellationToken cancellationToken = default)
	{
		if (provider == null)
			throw new ArgumentNullException(nameof(provider));

		if (nativeIdStorageProvider == null)
			throw new ArgumentNullException(nameof(nativeIdStorageProvider));

		if (nativeId == null)
			throw new ArgumentNullException(nameof(nativeId));

		var secId = await nativeIdStorageProvider.GetStorage(storageName).TryGetByNativeIdAsync(nativeId, cancellationToken);

		return secId == null ? null : await provider.LookupByIdAsync(secId.Value, cancellationToken);
	}

	/// <summary>
	/// To get the instrument by the instrument code.
	/// </summary>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <param name="code">Security code.</param>
	/// <param name="type">Security type.</param>
	/// <returns>The got instrument. If there is no instrument by given criteria, <see langword="null" /> is returned.</returns>
	[Obsolete("Use LookupByCodeAsync method instead.")]
	public static IEnumerable<Security> LookupByCode(this ISecurityProvider provider, string code, SecurityTypes? type = null)
		=> provider.LookupByCodeAsync(code, type).ToBlockingEnumerable();

	/// <summary>
	/// To get the instruments by the instrument code.
	/// </summary>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <param name="code">Security code.</param>
	/// <param name="type">Security type.</param>
	/// <returns>Found instruments, or all of them when neither the code nor the type is given.</returns>
	public static IAsyncEnumerable<Security> LookupByCodeAsync(this ISecurityProvider provider, string code, SecurityTypes? type = null)
	{
		if (provider == null)
			throw new ArgumentNullException(nameof(provider));

		return code.IsEmpty() && type == null
			? provider.LookupAllAsync()
			: provider.LookupAsync(new Security { Code = code, Type = type });
	}

	/// <summary>
	/// Get all available instruments.
	/// </summary>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <returns>All available instruments.</returns>
	[Obsolete("Use LookupAllAsync method instead.")]
	public static IEnumerable<Security> LookupAll(this ISecurityProvider provider)
		=> LookupAllAsync(provider).ToBlockingEnumerable();

	/// <summary>
	/// Get all available instruments.
	/// </summary>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <returns>All available instruments.</returns>
	public static IAsyncEnumerable<Security> LookupAllAsync(this ISecurityProvider provider)
	{
		if (provider == null)
			throw new ArgumentNullException(nameof(provider));

		return provider.LookupAsync(Extensions.LookupAllCriteriaMessage);
	}

	/// <summary>
	/// Get or create (if not exist).
	/// </summary>
	/// <param name="storage">Securities meta info storage.</param>
	/// <param name="id">Security ID.</param>
	/// <param name="creator">Creator.</param>
	/// <param name="isNew">Is newly created.</param>
	/// <returns>Security.</returns>
	[Obsolete("Use GetOrCreateAsync method instead.")]
	public static Security GetOrCreate(this ISecurityStorage storage, SecurityId id, Func<string, Security> creator, out bool isNew)
	{
		var (security, created) = AsyncHelper.Run(() => storage.GetOrCreateAsync(id, creator, default));
		isNew = created;
		return security;
	}

	/// <summary>
	/// Get or create (if not exist).
	/// </summary>
	/// <param name="storage">Securities meta info storage.</param>
	/// <param name="id">Security ID.</param>
	/// <param name="creator">Creator.</param>
	/// <param name="cancellationToken"><see cref="CancellationToken"/></param>
	/// <returns>Security and the flag whether it was newly created.</returns>
	public static async ValueTask<(Security security, bool isNew)> GetOrCreateAsync(this ISecurityStorage storage, SecurityId id, Func<string, Security> creator, CancellationToken cancellationToken)
	{
		if (storage is null)
			throw new ArgumentNullException(nameof(storage));

		if (id == default)
			throw new ArgumentNullException(nameof(id));

		if (creator is null)
			throw new ArgumentNullException(nameof(creator));

		var security = await storage.LookupByIdAsync(id, cancellationToken);

		if (security != null)
			return (security, false);

		security = creator(id.ToStringId());

		// SaveAsync with forced: false performs an atomic add-if-absent, so a sync lock
		// is not held across the await (Lock.Scope is monitor based and thread affine).
		await storage.SaveAsync(security, false, cancellationToken);

		// In case of a concurrent creation, return the canonical stored instance.
		var stored = await storage.LookupByIdAsync(id, cancellationToken);

		if (stored != null && !ReferenceEquals(stored, security))
			return (stored, false);

		return (security, true);
	}

	/// <summary>
	/// Get or create (if not exist).
	/// </summary>
	/// <param name="storage">Storage.</param>
	/// <param name="portfolioName">Portfolio code name.</param>
	/// <param name="creator">Creator.</param>
	/// <param name="isNew">Is newly created.</param>
	/// <returns>Portfolio.</returns>
	public static Portfolio GetOrCreatePortfolio(this IPositionStorage storage, string portfolioName, Func<string, Portfolio> creator, out bool isNew)
	{
		if (storage is null)
			throw new ArgumentNullException(nameof(storage));

		if (creator is null)
			throw new ArgumentNullException(nameof(creator));

		using (storage.EnterScope())
		{
			var portfolio = storage.LookupByPortfolioName(portfolioName);

			if (portfolio == null)
			{
				portfolio = creator(portfolioName);
				storage.Save(portfolio);
				isNew = true;
			}
			else
				isNew = false;

			return portfolio;
		}
	}

	/// <summary>
	/// Get or create (if not exist).
	/// </summary>
	/// <param name="storage">Storage.</param>
	/// <param name="portfolio">Portfolio.</param>
	/// <param name="security">Security.</param>
	/// <param name="strategyId">Strategy ID.</param>
	/// <param name="side">Side.</param>
	/// <param name="clientCode">Client code.</param>
	/// <param name="depoName">Depo name.</param>
	/// <param name="limitType">Limit type.</param>
	/// <param name="creator">Creator.</param>
	/// <param name="isNew">Is newly created.</param>
	/// <returns>Position.</returns>
	public static Position GetOrCreatePosition(this IPositionStorage storage, Portfolio portfolio, Security security, string strategyId, Sides? side, string clientCode, string depoName, TPlusLimits? limitType, Func<Portfolio, Security, string, Sides?, string, string, TPlusLimits?, Position> creator, out bool isNew)
	{
		if (storage is null)
			throw new ArgumentNullException(nameof(storage));

		if (portfolio is null)
			throw new ArgumentNullException(nameof(portfolio));

		if (security is null)
			throw new ArgumentNullException(nameof(security));

		if (creator is null)
			throw new ArgumentNullException(nameof(creator));

		using (storage.EnterScope())
		{
			var position = storage.GetPosition(portfolio, security, strategyId, side, clientCode, depoName, limitType);

			if (position == null)
			{
				position = creator(portfolio, security, strategyId, side, clientCode, depoName, limitType);
				storage.Save(position);
				isNew = true;
			}
			else
				isNew = false;

			return position;
		}
	}

	/// <summary>
	/// To delete all instruments.
	/// </summary>
	/// <param name="storage">Securities meta info storage.</param>
	/// <param name="cancellationToken"><see cref="CancellationToken"/></param>
	public static ValueTask DeleteAllAsync(this ISecurityStorage storage, CancellationToken cancellationToken)
	{
		if (storage is null)
			throw new ArgumentNullException(nameof(storage));

		return storage.DeleteByAsync(Extensions.LookupAllCriteriaMessage, cancellationToken);
	}

	/// <summary>
	/// To get the value of market data for the instrument.
	/// </summary>
	/// <typeparam name="T">The type of the market data field value.</typeparam>
	/// <param name="provider">The market data provider.</param>
	/// <param name="security">Security.</param>
	/// <param name="field">Market-data field.</param>
	/// <returns>The field value. If no data, the <see langword="null" /> will be returned.</returns>
	public static T GetSecurityValue<T>(this IMarketDataProvider provider, Security security, Level1Fields field)
	{
		if (provider == null)
			throw new ArgumentNullException(nameof(provider));

		if (security == null)
			throw new ArgumentNullException(nameof(security));

		return (T)provider.GetSecurityValue(security, field);
	}

	/// <summary>
	/// To get all market data values for the instrument.
	/// </summary>
	/// <param name="provider">The market data provider.</param>
	/// <param name="security">Security.</param>
	/// <returns>Filed values. If there is no data, <see langword="null" /> is returned.</returns>
	public static IDictionary<Level1Fields, object> GetSecurityValues(this IMarketDataProvider provider, Security security)
	{
		if (provider == null)
			throw new ArgumentNullException(nameof(provider));

		if (security == null)
			throw new ArgumentNullException(nameof(security));

		var fields = provider.GetLevel1Fields(security).ToArray();

		if (fields.IsEmpty())
			return null;

		return fields.ToDictionary(f => f, f => provider.GetSecurityValue(security, f));
	}

	/// <summary>
	/// Find <see cref="EntitiesExtensions.AllSecurity"/> instance in the specified provider.
	/// </summary>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <returns>Found instance.</returns>
	[Obsolete("Use GetAllSecurityAsync method instead.")]
	public static Security GetAllSecurity(this ISecurityProvider provider)
	{
		return provider.LookupById(default(SecurityId));
	}

	/// <summary>
	/// Find <see cref="EntitiesExtensions.AllSecurity"/> instance in the specified provider.
	/// </summary>
	/// <param name="provider">The provider of information about instruments.</param>
	/// <param name="cancellationToken"><see cref="CancellationToken"/></param>
	/// <returns>Found instance.</returns>
	public static ValueTask<Security> GetAllSecurityAsync(this ISecurityProvider provider, CancellationToken cancellationToken)
	{
		if (provider == null)
			throw new ArgumentNullException(nameof(provider));

		return provider.LookupByIdAsync(default(SecurityId), cancellationToken);
	}

	/// <summary>
	/// To check the correctness of the entered identifier.
	/// </summary>
	/// <param name="id">Security ID.</param>
	/// <returns>An error message text, or <see langword="null" /> if no error.</returns>
	public static string ValidateId(ref string id)
	{
		//
		// can be fixed via TraderHelper.SecurityIdToFolderName
		//
		//var invalidChars = Path.GetInvalidFileNameChars().Where(id.Contains).ToArray();
		//if (invalidChars.Any())
		//{
		//	return invalidChars.Select(c => c.To<string>()).Join(", ");
		//}

		var firstIndex = id.IndexOf('@');

		if (firstIndex == -1)
		{
			id += "@ALL";
			//return LocalizedStrings.BoardNotSpecified;
		}

		var lastIndex = id.LastIndexOf('@');

		if (firstIndex != lastIndex)
			return null;

		if (firstIndex == 0)
			return LocalizedStrings.SecCodeNotFilled;
		else if (firstIndex == (id.Length - 1))
			return LocalizedStrings.BoardNotSpecified;

		return null;
	}

	/// <summary>
	/// Convert depths to quotes.
	/// </summary>
	/// <param name="messages">Depths.</param>
	/// <returns>Quotes.</returns>
	public static IEnumerable<TimeQuoteChange> ToTimeQuotes(this IEnumerable<QuoteChangeMessage> messages)
	{
		if (messages == null)
			throw new ArgumentNullException(nameof(messages));

		return messages.SelectMany(d => d.ToTimeQuotes());
	}

	/// <summary>
	/// Convert depth to quotes.
	/// </summary>
	/// <param name="message">Depth.</param>
	/// <returns>Quotes.</returns>
	public static IEnumerable<TimeQuoteChange> ToTimeQuotes(this QuoteChangeMessage message)
	{
		if (message == null)
			throw new ArgumentNullException(nameof(message));

		return message.Asks.Select(q => new TimeQuoteChange(Sides.Sell, q, message)).Concat(message.Bids.Select(q => new TimeQuoteChange(Sides.Buy, q, message))).OrderByDescending(q => q.Quote.Price);
	}

	/// <summary>
	/// Is specified security id associated with the board.
	/// </summary>
	/// <param name="securityId">Security ID.</param>
	/// <param name="board">Board info.</param>
	/// <returns><see langword="true" />, if associated, otherwise, <see langword="false"/>.</returns>
	public static bool IsAssociated(this SecurityId securityId, ExchangeBoard board)
	{
		if (board == null)
			throw new ArgumentNullException(nameof(board));

		return securityId.IsAssociated(board.Code);
	}

	/// <summary>
	/// Lookup securities, portfolios and orders.
	/// </summary>
	/// <param name="connector">The connection of interaction with trade systems.</param>
	public static void LookupAll(this Connector connector)
	{
		if (connector is null)
			throw new ArgumentNullException(nameof(connector));

		connector.Subscribe(connector.BoardLookup);
		connector.Subscribe(connector.SecurityLookup);
		connector.Subscribe(connector.PortfolioLookup);
		connector.Subscribe(connector.OrderLookup);
	}

	/// <summary>
	/// Get adapter by portfolio.
	/// </summary>
	/// <param name="portfolioProvider">The portfolio based message adapter's provider.</param>
	/// <param name="adapterProvider">The message adapter's provider.</param>
	/// <param name="portfolio">Portfolio.</param>
	/// <returns>Found adapter or <see langword="null"/>.</returns>
	public static IMessageAdapter TryGetAdapter(this IPortfolioMessageAdapterProvider portfolioProvider, IMessageAdapterProvider adapterProvider, Portfolio portfolio)
	{
		if (portfolioProvider == null)
			throw new ArgumentNullException(nameof(portfolioProvider));

		if (adapterProvider == null)
			throw new ArgumentNullException(nameof(adapterProvider));

		if (portfolio == null)
			throw new ArgumentNullException(nameof(portfolio));

		return portfolioProvider.TryGetAdapter(adapterProvider.CurrentAdapters, portfolio);
	}

	/// <summary>
	/// Get adapter by portfolio.
	/// </summary>
	/// <param name="portfolioProvider">The portfolio based message adapter's provider.</param>
	/// <param name="adapters">All available adapters.</param>
	/// <param name="portfolio">Portfolio.</param>
	/// <returns>Found adapter or <see langword="null"/>.</returns>
	public static IMessageAdapter TryGetAdapter(this IPortfolioMessageAdapterProvider portfolioProvider, IEnumerable<IMessageAdapter> adapters, Portfolio portfolio)
	{
		if (portfolioProvider == null)
			throw new ArgumentNullException(nameof(portfolioProvider));

		if (adapters == null)
			throw new ArgumentNullException(nameof(adapters));

		if (portfolio == null)
			throw new ArgumentNullException(nameof(portfolio));

		var id = portfolioProvider.TryGetAdapter(portfolio.Name);

		if (id == null)
			return null;

		return adapters.FindById(id.Value);
	}

	/// <summary>
	/// Convert inner securities messages to basket.
	/// </summary>
	/// <typeparam name="TMessage">Message type.</typeparam>
	/// <param name="innerSecMessages">Inner securities messages.</param>
	/// <param name="security">Basket security.</param>
	/// <param name="processorProvider">Basket security processors provider.</param>
	/// <returns>Messages of basket securities.</returns>
	[Obsolete("Blocking sync-over-async wrapper. Use the IAsyncEnumerable overload instead.")]
	public static IEnumerable<TMessage> ToBasket<TMessage>(this IEnumerable<TMessage> innerSecMessages, Security security, IBasketSecurityProcessorProvider processorProvider)
		where TMessage : Message
	{
		var processor = processorProvider.CreateProcessor(security);

		return innerSecMessages.SelectMany(processor.Process).Cast<TMessage>();
	}

	/// <summary>
	/// Convert inner securities messages to basket.
	/// </summary>
	/// <typeparam name="TMessage">Message type.</typeparam>
	/// <param name="innerSecMessages">Inner securities messages.</param>
	/// <param name="security">Basket security.</param>
	/// <param name="processorProvider">Basket security processors provider.</param>
	/// <returns>Messages of basket securities.</returns>
	public static IAsyncEnumerable<TMessage> ToBasket<TMessage>(this IAsyncEnumerable<TMessage> innerSecMessages, Security security, IBasketSecurityProcessorProvider processorProvider)
		where TMessage : Message
	{
		if (innerSecMessages is null)
			throw new ArgumentNullException(nameof(innerSecMessages));

		if (processorProvider is null)
			throw new ArgumentNullException(nameof(processorProvider));

		if (security is null)
			throw new ArgumentNullException(nameof(security));

		return Impl(innerSecMessages, security, processorProvider);

		static async IAsyncEnumerable<TMessage> Impl(IAsyncEnumerable<TMessage> messages, Security security, IBasketSecurityProcessorProvider processorProvider, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			var processor = await processorProvider.CreateProcessorAsync(security, cancellationToken);

			await foreach (var msg in messages.WithCancellation(cancellationToken))
			{
				foreach (var result in processor.Process(msg))
				{
					if (result is TMessage typedResult)
						yield return typedResult;
				}
			}
		}
	}

	/// <summary>
	/// Create market data processor for basket securities.
	/// </summary>
	/// <param name="processorProvider">Basket security processors provider.</param>
	/// <param name="security">Basket security.</param>
	/// <returns>Market data processor for basket securities.</returns>
	[Obsolete("Blocking sync-over-async wrapper. Use CreateProcessorAsync instead.")]
	public static IBasketSecurityProcessor CreateProcessor(this IBasketSecurityProcessorProvider processorProvider, Security security)
		=> AsyncHelper.Run(() => processorProvider.CreateProcessorAsync(security, default));

	/// <summary>
	/// Create market data processor for basket securities and prepare it for processing.
	/// </summary>
	/// <param name="processorProvider">Basket security processors provider.</param>
	/// <param name="security">Basket security.</param>
	/// <param name="cancellationToken"><see cref="CancellationToken"/></param>
	/// <returns>Market data processor for basket securities.</returns>
	public static async ValueTask<IBasketSecurityProcessor> CreateProcessorAsync(this IBasketSecurityProcessorProvider processorProvider, Security security, CancellationToken cancellationToken)
	{
		if (processorProvider == null)
			throw new ArgumentNullException(nameof(processorProvider));

		if (security == null)
			throw new ArgumentNullException(nameof(security));

		var processor = processorProvider.GetProcessorType(security.BasketCode).CreateInstance<IBasketSecurityProcessor>(security);
		await processor.InitAsync(cancellationToken);
		return processor;
	}

	/// <summary>
	/// Is specified security is basket.
	/// </summary>
	/// <param name="security">Security.</param>
	/// <returns>Check result.</returns>
	public static bool IsBasket(this Security security)
	{
		if (security == null)
			throw new ArgumentNullException(nameof(security));

		return !security.BasketCode.IsEmpty();
	}

	/// <summary>
	/// Is specified security is index.
	/// </summary>
	/// <param name="security">Security.</param>
	/// <returns>Check result.</returns>
	public static bool IsIndex(this Security security)
	{
		if (security == null)
			throw new ArgumentNullException(nameof(security));

		return security.BasketCode is not null && BasketCodes.AllIndexes.Contains(security.BasketCode);
	}

	/// <summary>
	/// Is specified security is continuous.
	/// </summary>
	/// <param name="security">Security.</param>
	/// <returns>Check result.</returns>
	public static bool IsContinuous(this Security security)
	{
		if (security == null)
			throw new ArgumentNullException(nameof(security));

		return security.BasketCode is not null && BasketCodes.AllContinuous.Contains(security.BasketCode);
	}

	/// <summary>
	/// Is specified security is continuous.
	/// </summary>
	/// <param name="security">Security.</param>
	/// <returns>Check result.</returns>
	public static bool IsContinuous(this SecurityMessage security)
	{
		if (security == null)
			throw new ArgumentNullException(nameof(security));

		return security.BasketCode is not null && BasketCodes.AllContinuous.Contains(security.BasketCode);
	}

	/// <summary>
	/// Convert <see cref="Security"/> to <see cref="BasketSecurity"/> value.
	/// </summary>
	/// <param name="security">Security.</param>
	/// <param name="processorProvider">Basket security processors provider.</param>
	/// <returns>Instruments basket.</returns>
	public static BasketSecurity ToBasket(this Security security, IBasketSecurityProcessorProvider processorProvider)
	{
		if (security == null)
			throw new ArgumentNullException(nameof(security));

		if (processorProvider == null)
			throw new ArgumentNullException(nameof(processorProvider));

		var type = processorProvider.GetSecurityType(security.BasketCode);
		var basketSec = type.CreateInstance<BasketSecurity>();
		security.CopyTo(basketSec);
		return basketSec;
	}

	/// <summary>
	/// Convert <see cref="Security"/> to <see cref="BasketSecurity"/> value.
	/// </summary>
	/// <param name="security">Security.</param>
	/// <returns>Instruments basket.</returns>
	/// <typeparam name="TBasketSecurity">Basket security type.</typeparam>
	public static TBasketSecurity ToBasket<TBasketSecurity>(this Security security)
		where TBasketSecurity : BasketSecurity, new()
	{
		if (security == null)
			throw new ArgumentNullException(nameof(security));

		var basketSec = new TBasketSecurity();
		security.CopyTo(basketSec);
		return basketSec;
	}

	/// <summary>
	/// Compile mathematical formula.
	/// </summary>
	/// <param name="expression">Text expression.</param>
	/// <param name="fileSystem">File system.</param>
	/// <param name="tracker"><see cref="AssemblyLoadContextTracker"/></param>
	/// <returns>Compiled mathematical formula.</returns>
	[Obsolete("Blocking sync-over-async wrapper. Use CompileAsync instead.")]
	public static ExpressionFormula<decimal> Compile(this string expression, IFileSystem fileSystem, AssemblyLoadContextTracker tracker)
		=> AsyncContext.Run(() => CompileAsync(expression, fileSystem, tracker, default));

	/// <summary>
	/// Compile mathematical formula.
	/// </summary>
	/// <param name="expression">Text expression.</param>
	/// <param name="fileSystem">File system.</param>
	/// <param name="tracker"><see cref="AssemblyLoadContextTracker"/></param>
	/// <param name="cancellationToken"><see cref="CancellationToken"/></param>
	/// <returns>Compiled mathematical formula.</returns>
	public static Task<ExpressionFormula<decimal>> CompileAsync(this string expression, IFileSystem fileSystem, AssemblyLoadContextTracker tracker, CancellationToken cancellationToken)
		=> CompileAsync<decimal>(expression, fileSystem, tracker, cancellationToken);

	/// <summary>
	/// Compile mathematical formula.
	/// </summary>
	/// <typeparam name="TResult">Result type.</typeparam>
	/// <param name="expression">Text expression.</param>
	/// <param name="fileSystem">File system.</param>
	/// <param name="tracker"><see cref="AssemblyLoadContextTracker"/></param>
	/// <returns>Compiled mathematical formula.</returns>
	[Obsolete("Blocking sync-over-async wrapper. Use CompileAsync instead.")]
	public static ExpressionFormula<TResult> Compile<TResult>(this string expression, IFileSystem fileSystem, AssemblyLoadContextTracker tracker)
		=> AsyncContext.Run(() => CompileAsync<TResult>(expression, fileSystem, tracker, default));

	/// <summary>
	/// Compile mathematical formula.
	/// </summary>
	/// <typeparam name="TResult">Result type.</typeparam>
	/// <param name="expression">Text expression.</param>
	/// <param name="fileSystem">File system.</param>
	/// <param name="tracker"><see cref="AssemblyLoadContextTracker"/></param>
	/// <param name="cancellationToken"><see cref="CancellationToken"/></param>
	/// <returns>Compiled mathematical formula.</returns>
	/// <remarks>
	/// The formula is loaded into <paramref name="tracker"/> and lives as long as it does, so it is not kept for the next
	/// caller: what saves compiling the same text again is the registered <see cref="ICompilerCache"/>.
	/// </remarks>
	public static Task<ExpressionFormula<TResult>> CompileAsync<TResult>(this string expression, IFileSystem fileSystem, AssemblyLoadContextTracker tracker, CancellationToken cancellationToken)
		=> CodeExtensions.GetCSharpCompiler().Compile<TResult>(tracker, fileSystem, expression, ServicesRegistry.TryCompilerCache, cancellationToken);

	/// <summary>
	/// Create <see cref="IMessageAdapter"/>.
	/// </summary>
	/// <typeparam name="TAdapter">Adapter type.</typeparam>
	/// <param name="connector">The class to create connections to trading systems.</param>
	/// <param name="init">Initialize adapter.</param>
	/// <returns>The class to create connections to trading systems.</returns>
	public static TAdapter AddAdapter<TAdapter>(this Connector connector, Action<TAdapter> init)
		where TAdapter : IMessageAdapter
	{
		if (init is null)
			throw new ArgumentNullException(nameof(init));

		return (TAdapter)connector.AddAdapter(typeof(TAdapter), a => init((TAdapter)a));
	}

	/// <summary>
	/// Create <see cref="IMessageAdapter"/>.
	/// </summary>
	/// <param name="connector">The class to create connections to trading systems.</param>
	/// <param name="adapterType">Adapter type.</param>
	/// <param name="init">Initialize adapter.</param>
	/// <returns>The class to create connections to trading systems.</returns>
	public static IMessageAdapter AddAdapter(this Connector connector, Type adapterType, Action<IMessageAdapter> init)
	{
		if (connector is null)
			throw new ArgumentNullException(nameof(connector));

		if (adapterType is null)
			throw new ArgumentNullException(nameof(adapterType));

		if (init is null)
			throw new ArgumentNullException(nameof(init));

		var adapter = adapterType.CreateAdapter(connector.TransactionIdGenerator);
		init(adapter);
		connector.Adapter.InnerAdapters.Add(adapter);
		return adapter;
	}

	/// <summary>
	/// Determines whether the specified news related with StockSharp.
	/// </summary>
	/// <param name="news">News.</param>
	/// <returns>Check result.</returns>
	public static bool IsStockSharp(this News news)
	{
		if (news == null)
			throw new ArgumentNullException(nameof(news));

		return news.Source.EqualsIgnoreCase(Extensions.NewsStockSharpSource);
	}

	/// <summary>
	/// Indicator value.
	/// </summary>
	public static DataType IndicatorValue { get; } = DataType.Create<IIndicatorValue>();//.Immutable();

	/// <summary>
	/// Generate <see cref="SecurityId"/> security.
	/// </summary>
	/// <param name="generator"><see cref="SecurityIdGenerator"/></param>
	/// <param name="secCode">Security code.</param>
	/// <param name="board">Security board.</param>
	/// <returns><see cref="Security.Id"/> security.</returns>
	public static string GenerateId(this SecurityIdGenerator generator, string secCode/*, string secClass*/, ExchangeBoard board)
	{
		if (board is null)
			throw new ArgumentNullException(nameof(board));

		return generator.GenerateId(secCode, board.Code);
	}

	/// <summary>
	/// Convert <see cref="ChannelStates"/> value to <see cref="ProcessStates"/>.
	/// </summary>
	/// <param name="state"><see cref="ChannelStates"/> value.</param>
	/// <returns><see cref="ProcessStates"/> value.</returns>
	public static ProcessStates ToProcessState(this ChannelStates state)
		=> state switch
		{
			ChannelStates.Starting or ChannelStates.Stopped => ProcessStates.Stopped,
			ChannelStates.Stopping => ProcessStates.Stopping,
			ChannelStates.Started or ChannelStates.Suspending or ChannelStates.Suspended => ProcessStates.Started,
			_ => throw new ArgumentOutOfRangeException(nameof(state), state, LocalizedStrings.InvalidValue)
		};

	/// <summary>
	/// Convert <see cref="ProcessStates"/> value to <see cref="ChannelStates"/>.
	/// </summary>
	/// <param name="state"><see cref="ProcessStates"/> value.</param>
	/// <returns><see cref="ChannelStates"/> value.</returns>
	public static ChannelStates ToChannelState(this ProcessStates state)
		=> state switch
		{
			ProcessStates.Stopped => ChannelStates.Stopped,
			ProcessStates.Stopping => ChannelStates.Stopping,
			ProcessStates.Started => ChannelStates.Started,
			_ => throw new ArgumentOutOfRangeException(nameof(state), state, LocalizedStrings.InvalidValue)
		};

	private static async Task<FastCsvReader> CreateReaderAsync(this byte[] archive, Encoding encoding, CancellationToken cancellationToken)
		=> (await archive.UncompressAsync<GZipStream>(cancellationToken: cancellationToken)).To<Stream>().CreateCsvReader(encoding, false);

	/// <summary>
	/// Extract securities from the archive.
	/// </summary>
	/// <param name="archive">The archive.</param>
	/// <returns>Securities.</returns>
	public static IAsyncEnumerable<SecurityMessage> ExtractSecuritiesAsync(this byte[] archive)
	{
		if (archive is null)
			throw new ArgumentNullException(nameof(archive));

		return Impl(archive);

		static async IAsyncEnumerable<SecurityMessage> Impl(byte[] archive, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			var encoding = Encoding.UTF8;

			using var reader = await archive.CreateReaderAsync(encoding, cancellationToken);

			while (await reader.NextLineAsync(cancellationToken))
			{
				var security = reader.ReadSecurity();

				if (security.IsAllSecurity())
					continue;

				yield return security;
			}
		}
	}

	/// <summary>
	/// Extract boards from the archive.
	/// </summary>
	/// <param name="archive">The archive.</param>
	/// <returns>Boards.</returns>
	public static IAsyncEnumerable<BoardMessage> ExtractBoardsAsync(this byte[] archive)
	{
		if (archive is null)
			throw new ArgumentNullException(nameof(archive));

		return Impl(archive);

		static async IAsyncEnumerable<BoardMessage> Impl(byte[] archive, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			var encoding = Encoding.UTF8;
			using var reader = await archive.CreateReaderAsync(encoding, cancellationToken);

			while (await reader.NextLineAsync(cancellationToken))
				yield return await reader.ReadBoardAsync(encoding, cancellationToken);
		}
	}

	/// <summary>
	/// Get the total profit and loss (PnL) value.
	/// </summary>
	/// <param name="manager"><see cref="IPnLManager"/></param>
	/// <returns>Total profit and loss (PnL) value, which is the sum of unrealized and realized PnL.</returns>
	public static decimal GetPnL(this IPnLManager manager)
	{
		ArgumentNullException.ThrowIfNull(manager);
		return manager.UnrealizedPnL + manager.RealizedPnL;
	}

	/// <summary>
	/// Calculate the change in equity after commission.
	/// </summary>
	/// <param name="pnl">Realized plus unrealized profit and loss before commission.</param>
	/// <param name="commission">Cumulative commission at the same instant, if known.</param>
	/// <returns>Net profit and loss, including open positions.</returns>
	public static decimal GetNetPnL(decimal pnl, decimal? commission)
		=> pnl - commission.GetValueOrDefault();

	internal static FastCsvReader CreateCsvReader(this Stream stream, Encoding encoding, bool leaveOpen = true)
		=> new(stream, encoding, StringHelper.RN, leaveOpen);

	internal static CsvFileWriter CreateCsvWriter(this Stream stream, Encoding encoding = null, bool leaveOpen = true)
		=> new(new StreamWriter(stream, encoding, leaveOpen: leaveOpen)) { LineSeparator = StringHelper.RN };
}
