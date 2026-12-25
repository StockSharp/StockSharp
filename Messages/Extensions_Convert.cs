namespace StockSharp.Messages;

using System.Collections;
using System.Runtime.CompilerServices;

static partial class Extensions
{
	/// <summary>
	/// Convert <see cref="IOrderBookMessage"/> to <see cref="Level1ChangeMessage"/> value.
	/// </summary>
	/// <param name="message"><see cref="IOrderBookMessage"/> instance.</param>
	/// <returns><see cref="Level1ChangeMessage"/> instance.</returns>
	public static Level1ChangeMessage ToLevel1(this IOrderBookMessage message)
	{
		var b = message.GetBestBid();
		var a = message.GetBestAsk();

		var level1 = new Level1ChangeMessage
		{
			SecurityId = message.SecurityId,
			ServerTime = message.ServerTime,
		};

		if (b != null)
		{
			var bestBid = b.Value;

			level1.Add(Level1Fields.BestBidPrice, bestBid.Price);
			level1.Add(Level1Fields.BestBidVolume, bestBid.Volume);
		}

		if (a != null)
		{
			var bestAsk = a.Value;

			level1.Add(Level1Fields.BestAskPrice, bestAsk.Price);
			level1.Add(Level1Fields.BestAskVolume, bestAsk.Volume);
		}

		return level1;
	}

	/// <summary>
	/// Convert <see cref="CandleMessage"/> to <see cref="Level1ChangeMessage"/> value.
	/// </summary>
	/// <param name="message"><see cref="CandleMessage"/> instance.</param>
	/// <returns><see cref="Level1ChangeMessage"/> instance.</returns>
	public static Level1ChangeMessage ToLevel1(this CandleMessage message)
	{
		var level1 = new Level1ChangeMessage
		{
			SecurityId = message.SecurityId,
			ServerTime = message.CloseTime == default ? message.OpenTime : message.CloseTime,
		}
		.Add(Level1Fields.OpenPrice, message.OpenPrice)
		.Add(Level1Fields.HighPrice, message.HighPrice)
		.Add(Level1Fields.LowPrice, message.LowPrice)
		.Add(Level1Fields.ClosePrice, message.ClosePrice)
		.TryAdd(Level1Fields.Volume, message.TotalVolume)
		.TryAdd(Level1Fields.TradesCount, message.TotalTicks)
		.TryAdd(Level1Fields.OpenInterest, message.OpenInterest, true);

		return level1;
	}

	/// <summary>
	/// Convert <see cref="ExecutionMessage"/> to <see cref="Level1ChangeMessage"/> value.
	/// </summary>
	/// <param name="message"><see cref="ExecutionMessage"/> instance.</param>
	/// <returns><see cref="Level1ChangeMessage"/> instance.</returns>
	public static Level1ChangeMessage ToLevel1(this ExecutionMessage message)
	{
		var level1 = new Level1ChangeMessage
		{
			SecurityId = message.SecurityId,
			ServerTime = message.ServerTime,
		}
		.TryAdd(Level1Fields.LastTradeId, message.TradeId)
		.TryAdd(Level1Fields.LastTradeStringId, message.TradeStringId)
		.TryAdd(Level1Fields.LastTradePrice, message.TradePrice)
		.TryAdd(Level1Fields.LastTradeVolume, message.TradeVolume)
		.TryAdd(Level1Fields.LastTradeUpDown, message.IsUpTick)
		.TryAdd(Level1Fields.OpenInterest, message.OpenInterest, true)
		.TryAdd(Level1Fields.LastTradeOrigin, message.OriginSide);

		return level1;
	}

	/// <summary>
	/// To build level1 from the order books.
	/// </summary>
	/// <param name="quotes">Order books.</param>
	/// <returns>Level1.</returns>
	public static IEnumerable<Level1ChangeMessage> ToLevel1(this IEnumerable<QuoteChangeMessage> quotes)
	{
		if (quotes is null)
			throw new ArgumentNullException(nameof(quotes));

		foreach (var quote in quotes)
		{
			var l1Msg = new Level1ChangeMessage
			{
				SecurityId = quote.SecurityId,
				ServerTime = quote.ServerTime,
				BuildFrom = quote.BuildFrom ?? DataType.MarketDepth,
			};

			if (quote.Bids.Length > 0)
			{
				l1Msg
					.TryAdd(Level1Fields.BestBidPrice, quote.Bids[0].Price)
					.TryAdd(Level1Fields.BestBidVolume, quote.Bids[0].Volume);
			}

			if (quote.Asks.Length > 0)
			{
				l1Msg
					.TryAdd(Level1Fields.BestAskPrice, quote.Asks[0].Price)
					.TryAdd(Level1Fields.BestAskVolume, quote.Asks[0].Volume);
			}

			yield return l1Msg;
		}
	}

	/// <summary>
	/// To tick trade from the order log.
	/// </summary>
	/// <param name="item">Order log item.</param>
	/// <returns>Tick trade.</returns>
	public static ExecutionMessage ToTick(this ExecutionMessage item)
	{
		if (item == null)
			throw new ArgumentNullException(nameof(item));

		if (item.DataType != DataType.OrderLog)
			throw new ArgumentException(nameof(item));

		return new ExecutionMessage
		{
			DataTypeEx = DataType.Ticks,
			SecurityId = item.SecurityId,
			TradeId = item.TradeId,
			TradeStringId = item.TradeStringId,
			TradePrice = item.TradePrice,
			TradeStatus = item.TradeStatus,
			TradeVolume = item.OrderVolume,
			ServerTime = item.ServerTime,
			LocalTime = item.LocalTime,
			IsSystem = item.IsSystem,
			OpenInterest = item.OpenInterest,
			OriginSide = item.OriginSide,
			//OriginSide = prevItem.Item2 == Sides.Buy
			//	? (prevItem.Item1 > item.OrderId ? Sides.Buy : Sides.Sell)
			//	: (prevItem.Item1 > item.OrderId ? Sides.Sell : Sides.Buy),
			BuildFrom = DataType.OrderLog,
		};
	}

	/// <summary>
	/// To build tick trades from the orders log.
	/// </summary>
	/// <param name="items">Orders log lines.</param>
	/// <returns>Tick trades.</returns>
	public static IEnumerable<ExecutionMessage> ToTicks(this IEnumerable<ExecutionMessage> items)
		=> items.ToAsyncEnumerable().ToTicks().ToBlockingEnumerable();

	/// <summary>
	/// To build level1 from the orders log.
	/// </summary>
	/// <param name="items">Orders log lines.</param>
	/// <param name="builder">Order log to market depth builder.</param>
	/// <param name="interval">The interval of the order book generation. The default is <see cref="TimeSpan.Zero"/>, which means order books generation at each new item of orders log.</param>
	/// <returns>Tick trades.</returns>
	public static IEnumerable<Level1ChangeMessage> ToLevel1(this IEnumerable<ExecutionMessage> items, IOrderLogMarketDepthBuilder builder, TimeSpan interval = default)
		=> items.ToAsyncEnumerable().ToLevel1(builder, interval).ToBlockingEnumerable();

	/// <summary>
	/// To convert level1 data into tick data.
	/// </summary>
	/// <param name="level1">Level1 data.</param>
	/// <returns>Tick data.</returns>
	public static IEnumerable<ExecutionMessage> ToTicks(this IEnumerable<Level1ChangeMessage> level1)
		=> level1.ToAsyncEnumerable().ToTicks().ToBlockingEnumerable();

	/// <summary>
	/// To check, are there tick data in the level1 data.
	/// </summary>
	/// <param name="level1">Level1 data.</param>
	/// <returns>The test result.</returns>
	public static bool IsContainsTick(this Level1ChangeMessage level1)
	{
		if (level1 == null)
			throw new ArgumentNullException(nameof(level1));

		return level1.Changes.ContainsKey(Level1Fields.LastTradePrice);
	}

	/// <summary>
	/// To convert level1 data into tick data.
	/// </summary>
	/// <param name="level1">Level1 data.</param>
	/// <returns>Tick data.</returns>
	public static ExecutionMessage ToTick(this Level1ChangeMessage level1)
	{
		if (level1 == null)
			throw new ArgumentNullException(nameof(level1));

		return new ExecutionMessage
		{
			DataTypeEx = DataType.Ticks,
			SecurityId = level1.SecurityId,
			TradeId = (long?)level1.TryGet(Level1Fields.LastTradeId),
			TradePrice = level1.TryGetDecimal(Level1Fields.LastTradePrice),
			TradeVolume = level1.TryGetDecimal(Level1Fields.LastTradeVolume),
			OriginSide = (Sides?)level1.TryGet(Level1Fields.LastTradeOrigin),
			ServerTime = (DateTime?)level1.TryGet(Level1Fields.LastTradeTime) ?? level1.ServerTime,
			IsUpTick = (bool?)level1.TryGet(Level1Fields.LastTradeUpDown),
			LocalTime = level1.LocalTime,
			BuildFrom = level1.BuildFrom ?? DataType.Level1,
		};
	}

	/// <summary>
	/// To check, are there <see cref="DataType.IsCandles"/> in the level1 data.
	/// </summary>
	/// <param name="level1">Level1 data.</param>
	/// <returns>The test result.</returns>
	public static bool IsContainsCandle(this Level1ChangeMessage level1)
	{
		if (level1 is null)
			throw new ArgumentNullException(nameof(level1));

		var changes = level1.Changes;

		return
			changes.ContainsKey(Level1Fields.OpenPrice) ||
			changes.ContainsKey(Level1Fields.HighPrice) ||
			changes.ContainsKey(Level1Fields.LowPrice) ||
			changes.ContainsKey(Level1Fields.ClosePrice);
	}

	/// <summary>
	/// To convert level1 data into order books.
	/// </summary>
	/// <param name="level1">Level1 data.</param>
	/// <returns>Market depths.</returns>
	public static IEnumerable<QuoteChangeMessage> ToOrderBooks(this IEnumerable<Level1ChangeMessage> level1)
		=> level1.ToAsyncEnumerable().ToOrderBooks().ToBlockingEnumerable();

	/// <summary>
	/// To check, are there quotes in the level1.
	/// </summary>
	/// <param name="level1">Level1 data.</param>
	/// <returns>Quotes.</returns>
	public static bool IsContainsQuotes(this Level1ChangeMessage level1)
	{
		if (level1 == null)
			throw new ArgumentNullException(nameof(level1));

		var changes = level1.Changes;
		return changes.ContainsKey(Level1Fields.BestBidPrice) || changes.ContainsKey(Level1Fields.BestAskPrice)
			|| changes.ContainsKey(Level1Fields.BestBidVolume) || changes.ContainsKey(Level1Fields.BestAskVolume);
	}

	/// <summary>
	/// Build market depths from order log.
	/// </summary>
	/// <param name="items">Orders log lines.</param>
	/// <param name="builder">Order log to market depth builder.</param>
	/// <param name="interval">The interval of the order book generation. The default is <see cref="TimeSpan.Zero"/>, which means order books generation at each new item of orders log.</param>
	/// <param name="maxDepth">The maximal depth of order book. The default is <see cref="Int32.MaxValue"/>, which means endless depth.</param>
	/// <returns>Market depths.</returns>
	public static IEnumerable<QuoteChangeMessage> ToOrderBooks(this IEnumerable<ExecutionMessage> items, IOrderLogMarketDepthBuilder builder, TimeSpan interval = default, int maxDepth = int.MaxValue)
	{
		var snapshotSent = false;
		var prevTime = default(DateTime?);

		foreach (var item in items)
		{
			if (!snapshotSent)
			{
				yield return builder.GetSnapshot(item.ServerTime);
				snapshotSent = true;
			}

			var depth = builder.Update(item);
			if (depth is null)
				continue;

			if (prevTime != null && (depth.ServerTime - prevTime.Value) < interval)
				continue;

			if (maxDepth < int.MaxValue)
			{
				depth = builder.GetSnapshot(item.ServerTime); // cannot trim incremental book

				depth.Bids = [.. depth.Bids.Take(maxDepth)];
				depth.Asks = [.. depth.Asks.Take(maxDepth)];
			}
			else if (interval != default)
			{
				depth = builder.GetSnapshot(item.ServerTime); // cannot return incrementals if interval is set
			}

			yield return depth;

			prevTime = depth.ServerTime;
		}
	}

	/// <summary>
	/// To build order books from incremental updates.
	/// </summary>
	/// <param name="books">Order books (may be incremental).</param>
	/// <param name="logs">Logs.</param>
	/// <returns>Full order books.</returns>
	public static IAsyncEnumerable<QuoteChangeMessage> BuildIfNeed(this IAsyncEnumerable<QuoteChangeMessage> books, ILogReceiver logs = null)
	{
		if (books is null)
			throw new ArgumentNullException(nameof(books));

		return Impl(books, logs);

		static async IAsyncEnumerable<QuoteChangeMessage> Impl(IAsyncEnumerable<QuoteChangeMessage> books, ILogReceiver logs, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			var builders = new Dictionary<SecurityId, OrderBookIncrementBuilder>();

			await foreach (var book in books.WithCancellation(cancellationToken))
			{
				if (book.State != null)
				{
					var builder = builders.SafeAdd(book.SecurityId, key => new OrderBookIncrementBuilder(key) { Parent = logs ?? LogManager.Instance?.Application });
					var change = builder.TryApply(book);

					if (change != null)
						yield return change;
				}
				else
					yield return book;
			}
		}
	}

	/// <summary>
	/// To build level1 from the order books.
	/// </summary>
	/// <param name="quotes">Order books.</param>
	/// <returns>Level1.</returns>
	public static IAsyncEnumerable<Level1ChangeMessage> ToLevel1(this IAsyncEnumerable<QuoteChangeMessage> quotes)
	{
		if (quotes is null)
			throw new ArgumentNullException(nameof(quotes));

		return Impl(quotes);

		static async IAsyncEnumerable<Level1ChangeMessage> Impl(IAsyncEnumerable<QuoteChangeMessage> quotes, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			await foreach (var quote in quotes.WithCancellation(cancellationToken))
			{
				var l1Msg = new Level1ChangeMessage
				{
					SecurityId = quote.SecurityId,
					ServerTime = quote.ServerTime,
					BuildFrom = quote.BuildFrom ?? DataType.MarketDepth,
				};

				if (quote.Bids.Length > 0)
				{
					l1Msg
						.TryAdd(Level1Fields.BestBidPrice, quote.Bids[0].Price)
						.TryAdd(Level1Fields.BestBidVolume, quote.Bids[0].Volume);
				}

				if (quote.Asks.Length > 0)
				{
					l1Msg
						.TryAdd(Level1Fields.BestAskPrice, quote.Asks[0].Price)
						.TryAdd(Level1Fields.BestAskVolume, quote.Asks[0].Volume);
				}

				yield return l1Msg;
			}
		}
	}

	/// <summary>
	/// To build tick trades from the orders log.
	/// </summary>
	/// <param name="items">Orders log lines.</param>
	/// <returns>Tick trades.</returns>
	public static IAsyncEnumerable<ExecutionMessage> ToTicks(this IAsyncEnumerable<ExecutionMessage> items)
	{
		if (items is null)
			throw new ArgumentNullException(nameof(items));

		return Impl(items);

		static async IAsyncEnumerable<ExecutionMessage> Impl(IAsyncEnumerable<ExecutionMessage> items, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			var tradesByNum = new HashSet<long>();
			var tradesByString = new HashSet<string>(StringComparer.InvariantCultureIgnoreCase);

			await foreach (var currItem in items.WithCancellation(cancellationToken))
			{
				if (currItem.TradeId != null)
				{
					var tradeId = currItem.TradeId.Value;
					if (!tradesByNum.Add(tradeId))
						continue;

					yield return currItem.ToTick();
				}
				else if (!currItem.TradeStringId.IsEmpty())
				{
					var tradeId = currItem.TradeStringId;
					if (!tradesByString.Add(tradeId))
						continue;

					yield return currItem.ToTick();
				}
			}
		}
	}

	/// <summary>
	/// To build level1 from the orders log.
	/// </summary>
	/// <param name="items">Orders log lines.</param>
	/// <param name="builder">Order log to market depth builder.</param>
	/// <param name="interval">The interval of the order book generation. The default is <see cref="TimeSpan.Zero"/>, which means order books generation at each new item of orders log.</param>
	/// <returns>Tick trades.</returns>
	public static IAsyncEnumerable<Level1ChangeMessage> ToLevel1(this IAsyncEnumerable<ExecutionMessage> items, IOrderLogMarketDepthBuilder builder, TimeSpan interval = default)
	{
		if (builder == null)
			return items.ToLevel1FromTicks();
		else
			return items.ToOrderBooks(builder, interval).BuildIfNeed().ToLevel1();
	}

	private static IAsyncEnumerable<Level1ChangeMessage> ToLevel1FromTicks(this IAsyncEnumerable<ExecutionMessage> items)
	{
		if (items is null)
			throw new ArgumentNullException(nameof(items));

		return Impl(items);

		static async IAsyncEnumerable<Level1ChangeMessage> Impl(IAsyncEnumerable<ExecutionMessage> items, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			await foreach (var tick in items.WithCancellation(cancellationToken))
			{
				var l1Msg = new Level1ChangeMessage
				{
					SecurityId = tick.SecurityId,
					ServerTime = tick.ServerTime,
					LocalTime = tick.LocalTime,
				}
				.TryAdd(Level1Fields.LastTradeId, tick.TradeId)
				.TryAdd(Level1Fields.LastTradeStringId, tick.TradeStringId)
				.TryAdd(Level1Fields.LastTradePrice, tick.TradePrice)
				.TryAdd(Level1Fields.LastTradeVolume, tick.TradeVolume)
				.TryAdd(Level1Fields.LastTradeUpDown, tick.IsUpTick)
				.TryAdd(Level1Fields.LastTradeOrigin, tick.OriginSide)
				;

				if (!l1Msg.HasChanges())
					continue;

				yield return l1Msg;
			}
		}
	}

	/// <summary>
	/// To convert level1 data into tick data.
	/// </summary>
	/// <param name="level1">Level1 data.</param>
	/// <returns>Tick data.</returns>
	public static IAsyncEnumerable<ExecutionMessage> ToTicks(this IAsyncEnumerable<Level1ChangeMessage> level1)
	{
		if (level1 is null)
			throw new ArgumentNullException(nameof(level1));

		return Impl(level1);

		static async IAsyncEnumerable<ExecutionMessage> Impl(IAsyncEnumerable<Level1ChangeMessage> level1, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			await foreach (var l1 in level1.WithCancellation(cancellationToken))
			{
				if (!l1.IsContainsTick())
					continue;

				yield return l1.ToTick();
			}
		}
	}

	/// <summary>
	/// To convert level1 data into order books.
	/// </summary>
	/// <param name="level1">Level1 data.</param>
	/// <returns>Market depths.</returns>
	public static IAsyncEnumerable<QuoteChangeMessage> ToOrderBooks(this IAsyncEnumerable<Level1ChangeMessage> level1)
	{
		if (level1 is null)
			throw new ArgumentNullException(nameof(level1));

		return Impl(level1);

		static async IAsyncEnumerable<QuoteChangeMessage> Impl(IAsyncEnumerable<Level1ChangeMessage> level1, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			var books = new Dictionary<SecurityId, (decimal Bid, decimal BidVolume, decimal Ask, decimal AskVolume)>();

			await foreach (var l1 in level1.WithCancellation(cancellationToken))
			{
				if (!l1.IsContainsQuotes())
					continue;

				books.TryGetValue(l1.SecurityId, out var previous);
				var bid = l1.TryGetDecimal(Level1Fields.BestBidPrice) ?? previous.Bid;
				var ask = l1.TryGetDecimal(Level1Fields.BestAskPrice) ?? previous.Ask;
				var bidVolume = l1.TryGetDecimal(Level1Fields.BestBidVolume) ?? previous.BidVolume;
				var askVolume = l1.TryGetDecimal(Level1Fields.BestAskVolume) ?? previous.AskVolume;

				// A size can arrive before its price. Keep it, but only publish a visible change.
				books[l1.SecurityId] = (bid, bidVolume, ask, askVolume);
				if (previous.Bid == bid && previous.Ask == ask
					&& (bid == 0 || previous.BidVolume == bidVolume)
					&& (ask == 0 || previous.AskVolume == askVolume))
					continue;

				yield return new QuoteChangeMessage
				{
					SecurityId = l1.SecurityId,
					LocalTime = l1.LocalTime,
					ServerTime = l1.ServerTime,
					Bids = bid == 0 ? [] : [new QuoteChange(bid, bidVolume)],
					Asks = ask == 0 ? [] : [new QuoteChange(ask, askVolume)],
					BuildFrom = l1.BuildFrom ?? DataType.Level1,
				};
			}
		}
	}

	/// <summary>
	/// Build market depths from order log.
	/// </summary>
	/// <param name="items">Orders log lines.</param>
	/// <param name="builder">Order log to market depth builder.</param>
	/// <param name="interval">The interval of the order book generation. The default is <see cref="TimeSpan.Zero"/>, which means order books generation at each new item of orders log.</param>
	/// <param name="maxDepth">The maximal depth of order book. The default is <see cref="Int32.MaxValue"/>, which means endless depth.</param>
	/// <returns>Market depths.</returns>
	public static IAsyncEnumerable<QuoteChangeMessage> ToOrderBooks(this IAsyncEnumerable<ExecutionMessage> items, IOrderLogMarketDepthBuilder builder, TimeSpan interval = default, int maxDepth = int.MaxValue)
	{
		if (items is null)
			throw new ArgumentNullException(nameof(items));

		if (builder is null)
			throw new ArgumentNullException(nameof(builder));

		return Impl(items, builder, interval, maxDepth);

		static async IAsyncEnumerable<QuoteChangeMessage> Impl(IAsyncEnumerable<ExecutionMessage> items, IOrderLogMarketDepthBuilder builder, TimeSpan interval, int maxDepth, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			var snapshotSent = false;
			var prevTime = default(DateTime?);

			await foreach (var item in items.WithCancellation(cancellationToken))
			{
				if (!snapshotSent)
				{
					yield return builder.GetSnapshot(item.ServerTime);
					snapshotSent = true;
				}

				var depth = builder.Update(item);
				if (depth is null)
					continue;

				if (prevTime != null && (depth.ServerTime - prevTime.Value) < interval)
					continue;

				if (maxDepth < int.MaxValue)
				{
					depth = builder.GetSnapshot(item.ServerTime);

					depth.Bids = [.. depth.Bids.Take(maxDepth)];
					depth.Asks = [.. depth.Asks.Take(maxDepth)];
				}
				else if (interval != default)
				{
					depth = builder.GetSnapshot(item.ServerTime);
				}

				yield return depth;

				prevTime = depth.ServerTime;
			}
		}
	}
}
