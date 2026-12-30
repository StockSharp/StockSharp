namespace StockSharp.Algo.Candles.Compression;

/// <summary>
/// Candle builder processing logic.
/// </summary>
public interface ICandleBuilderManager
{
	/// <summary>
	/// Send out finished candles when they received.
	/// </summary>
	bool SendFinishedCandlesImmediatelly { get; set; }

	/// <summary>
	/// Storage buffer.
	/// </summary>
	IStorageBuffer Buffer { get; set; }

	/// <summary>
	/// Process a message going into the inner adapter.
	/// </summary>
	/// <param name="message">Incoming message.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Processing result.</returns>
	ValueTask<(Message[] toInner, Message[] toOut)> ProcessInMessageAsync(Message message, CancellationToken cancellationToken);

	/// <summary>
	/// Process a message coming from the inner adapter.
	/// </summary>
	/// <param name="message">Outgoing message.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Processing result.</returns>
	ValueTask<(Message forward, Message[] extraOut)> ProcessOutMessageAsync(Message message, CancellationToken cancellationToken);
}

/// <summary>
/// Candle builder processing implementation.
/// </summary>
public sealed class CandleBuilderManager : ICandleBuilderManager
{
	private enum SeriesStates
	{
		None,
		Regular,
		SmallTimeFrame,
		Compress,
	}

	private sealed class SeriesInfo : ICandleBuilderSubscription
	{
		public SeriesInfo(MarketDataMessage original, MarketDataMessage current)
		{
			Original = original ?? throw new ArgumentNullException(nameof(original));
			Current = current;
		}

		public long Id => Original.TransactionId;

		MarketDataMessage ICandleBuilderSubscription.Message => Original;

		public MarketDataMessage Original { get; }

		public Dictionary<SecurityId, SeriesInfo> Child { get; } = [];

		private MarketDataMessage _current;

		public MarketDataMessage Current
		{
			get => _current;
			set => _current = value ?? throw new ArgumentNullException(nameof(value));
		}

		public SeriesStates State { get; set; } = SeriesStates.None;

		public BiggerTimeFrameCandleCompressor BigTimeFrameCompressor { get; set; }

		public ICandleBuilderValueTransform Transform { get; set; }

		public DateTime? LastTime { get; set; }
		public long? Count { get; set; }

		CandleMessage ICandleBuilderSubscription.CurrentCandle { get; set; }

		public CandleMessage NonFinishedCandle { get; set; }

		public VolumeProfileBuilder VolumeProfile { get; set; }

		public long? LiveCandleTransactionId { get; set; }

		public bool IsCountExhausted => Count <= 0;
	}

	private readonly AsyncLock _sync = new();

	private readonly Dictionary<long, SeriesInfo> _series = [];
	private readonly Dictionary<long, long> _replaceId = [];
	private readonly HashSet<long> _finishedSubscriptions = [];
	private readonly CandleBuilderProvider _candleBuilderProvider;
	private readonly bool _cloneOutCandles;

	private readonly ILogReceiver _logReceiver;
	private readonly IdGenerator _idGenerator;
	private readonly IMessageAdapterWrapper _adapter;

	/// <summary>
	/// Initializes a new instance of the <see cref="CandleBuilderManager"/>.
	/// </summary>
	/// <param name="logReceiver">Log receiver.</param>
	/// <param name="idGenerator">Transaction id generator.</param>
	/// <param name="adapter">Adapter wrapper used for loopback messages and inner adapter access.</param>
	/// <param name="sendFinishedCandlesImmediatelly">Send finished candles immediately.</param>
	/// <param name="buffer">Storage buffer.</param>
	/// <param name="cloneOutCandles">Indicates whether outgoing candles should be cloned before emitting.</param>
	/// <param name="candleBuilderProvider">Candle builders provider.</param>
	public CandleBuilderManager(ILogReceiver logReceiver, IdGenerator idGenerator, IMessageAdapterWrapper adapter, bool sendFinishedCandlesImmediatelly, IStorageBuffer buffer, bool cloneOutCandles, CandleBuilderProvider candleBuilderProvider)
	{
		_logReceiver = logReceiver ?? throw new ArgumentNullException(nameof(logReceiver));
		_idGenerator = idGenerator ?? throw new ArgumentNullException(nameof(idGenerator));
		_adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
		SendFinishedCandlesImmediatelly = sendFinishedCandlesImmediatelly;
		Buffer = buffer;
		_candleBuilderProvider = candleBuilderProvider ?? throw new ArgumentNullException(nameof(candleBuilderProvider));
		_cloneOutCandles = cloneOutCandles;
	}

	/// <inheritdoc />
	public bool SendFinishedCandlesImmediatelly { get; set; }

	/// <inheritdoc />
	public IStorageBuffer Buffer { get; set; }

	private IMessageAdapter InnerAdapter => _adapter.InnerAdapter;

	/// <inheritdoc />
	public async ValueTask<(Message[] toInner, Message[] toOut)> ProcessInMessageAsync(Message message, CancellationToken cancellationToken)
	{
		switch (message.Type)
		{
			case MessageTypes.Reset:
			{
				using (await _sync.LockAsync(cancellationToken))
				{
					_series.Clear();
					_replaceId.Clear();
					_finishedSubscriptions.Clear();
				}

				return ([message], []);
			}

			case MessageTypes.MarketData:
				return await ProcessMarketDataAsync((MarketDataMessage)message, cancellationToken);

			default:
				return ([message], []);
		}
	}

	/// <inheritdoc />
	public async ValueTask<(Message forward, Message[] extraOut)> ProcessOutMessageAsync(Message message, CancellationToken cancellationToken)
	{
		var extraOut = new List<Message>();
		var forward = message;

		switch (message.Type)
		{
			case MessageTypes.SubscriptionResponse:
			{
				Buffer?.ProcessOutMessage(message);

				var response = (SubscriptionResponseMessage)message;
				var requestId = response.OriginalTransactionId;

				var (series, _) = await TryGetSeries(requestId, cancellationToken);

				if (series == null)
					break;

				if (response.IsOk())
				{
					if (series.Id == requestId)
						extraOut.Add(message);
				}
				else
					await UpgradeSubscriptionAsync(series, response, null, extraOut, cancellationToken);

				forward = null;
				break;
			}

			case MessageTypes.SubscriptionFinished:
			{
				Buffer?.ProcessOutMessage(message);

				var finishMsg = (SubscriptionFinishedMessage)message;
				var subscriptionId = finishMsg.OriginalTransactionId;

				var (series, _) = await TryGetSeries(subscriptionId, cancellationToken);

				if (series == null)
					break;

				await UpgradeSubscriptionAsync(series, null, finishMsg, extraOut, cancellationToken);
				forward = null;
				break;
			}

			case MessageTypes.SubscriptionOnline:
			{
				var onlineMsg = (SubscriptionOnlineMessage)message;
				var subscriptionId = onlineMsg.OriginalTransactionId;

				using (await _sync.LockAsync(cancellationToken))
				{
					if (_series.ContainsKey(subscriptionId))
						_logReceiver.AddInfoLog("Series online {0}.", subscriptionId);

					if (_replaceId.TryGetValue(subscriptionId, out var originalId))
						onlineMsg.OriginalTransactionId = originalId;
				}

				break;
			}

			case MessageTypes.Execution:
			case MessageTypes.QuoteChange:
			case MessageTypes.Level1Change:
			{
				if (message.Type == MessageTypes.QuoteChange && ((QuoteChangeMessage)message).State != null)
					break;

				if (message.Type == MessageTypes.Execution && !((ExecutionMessage)message).IsMarketData())
					break;

				var subscrMsg = (ISubscriptionIdMessage)message;

				if (await ProcessValueAsync(subscrMsg, extraOut, cancellationToken))
				{
					Buffer?.ProcessOutMessage(message);
					forward = null;
				}

				break;
			}

			default:
			{
				if (message is CandleMessage candleMsg)
				{
					if (candleMsg.Type == MessageTypes.CandleTimeFrame)
					{
						if (await ProcessCandleSubscriptionsAsync(candleMsg, ProcessTimeFrameCandleAsync, extraOut, cancellationToken))
							forward = null;
					}
					else
					{
						if (await ProcessCandleSubscriptionsAsync(candleMsg, ProcessCandleAsync, extraOut, cancellationToken))
							forward = null;
					}
				}

				break;
			}
		}

		return (forward, extraOut.ToArray());
	}

	private async ValueTask<(Message[] toInner, Message[] toOut)> ProcessMarketDataAsync(MarketDataMessage mdMsg, CancellationToken cancellationToken)
	{
		var transactionId = mdMsg.TransactionId;

		if (mdMsg.IsSubscribe)
		{
			if (!_candleBuilderProvider.IsRegistered(mdMsg.DataType2.MessageType))
				return ([mdMsg], []);

			using (await _sync.LockAsync(cancellationToken))
			{
				if (_replaceId.ContainsKey(transactionId))
					return ([mdMsg], []);
			}

			var isLoadOnly = mdMsg.BuildMode == MarketDataBuildModes.Load;

			if (mdMsg.IsCalcVolumeProfile)
			{
				if (!InnerAdapter.IsSupportCandlesPriceLevels(mdMsg))
				{
					if (isLoadOnly)
					{
						return ([], [transactionId.CreateNotSupported()]);
					}
					else
					{
						var build = await TrySubscribeBuildAsync(mdMsg, cancellationToken);
						if (build == null)
							return ([], [transactionId.CreateNotSupported()]);

						return ([build], []);
					}
				}
			}

			if (mdMsg.BuildMode == MarketDataBuildModes.Build && mdMsg.BuildFrom?.IsTFCandles != true)
			{
				var build = await TrySubscribeBuildAsync(mdMsg, cancellationToken);
				if (build == null)
					return ([], [transactionId.CreateNotSupported()]);

				return ([build], []);
			}

			if (mdMsg.DataType2.IsTFCandles)
			{
				var originalTf = mdMsg.GetTimeFrame();
				var timeFrames = await InnerAdapter.GetTimeFramesAsync(mdMsg.SecurityId, mdMsg.From, mdMsg.To).ToArrayAsync(cancellationToken);

				// A series asked to be built from a smaller time frame is built from it even where the source offers the series itself.
				var buildFrom = mdMsg.BuildMode == MarketDataBuildModes.Build ? mdMsg.BuildFrom : null;

				if (buildFrom is not null && !CanBuildFrom(buildFrom.GetTimeFrame(), originalTf, timeFrames))
					return ([], [transactionId.CreateNotSupported()]);

				if (buildFrom is null && (timeFrames.Contains(originalTf) || InnerAdapter.CheckTimeFrameByRequest))
				{
					if (!mdMsg.SecurityId.IsAllSecurity())
					{
						_logReceiver.AddDebugLog("Origin tf: {0}", originalTf);

						var original = mdMsg.TypedClone();

						if (mdMsg.To == null &&
							mdMsg.BuildMode == MarketDataBuildModes.LoadAndBuild &&
							!mdMsg.IsFinishedOnly &&
							!InnerAdapter.IsSupportCandlesUpdates(mdMsg) &&
							await InnerAdapter.TryGetCandlesBuildFromAsync(original, _candleBuilderProvider, cancellationToken) != null)
						{
							mdMsg.To = _logReceiver.CurrentTime;
						}

						using (await _sync.LockAsync(cancellationToken))
						{
							_series.Add(transactionId, new SeriesInfo(original, original)
							{
								State = SeriesStates.Regular,
								LastTime = original.From,
								Count = original.Count,
							});
							_finishedSubscriptions.Remove(transactionId);
						}
					}

					return ([mdMsg], []);
				}

				if (isLoadOnly)
					return ([], [transactionId.CreateNotSupported()]);

				if (buildFrom is not null || mdMsg.AllowBuildFromSmallerTimeFrame)
				{
					var smaller = buildFrom ?? timeFrames
					    .FilterSmallerTimeFrames(originalTf)
					    .OrderByDescending()
					    .FirstOr()?
						.TimeFrame();

					if (smaller is DataType s)
					{
						_logReceiver.AddInfoLog("Smaller tf: {0}->{1}", originalTf, s.Arg);

						var original = mdMsg.TypedClone();

						var current = original.TypedClone();
						current.DataType2 = s;
						AskForTheTimeOfCount(original, current);

						using (await _sync.LockAsync(cancellationToken))
						{
							_series.Add(transactionId, new SeriesInfo(original, current)
							{
								State = SeriesStates.SmallTimeFrame,
								BigTimeFrameCompressor = new BiggerTimeFrameCandleCompressor(original, _candleBuilderProvider.Get(typeof(TimeFrameCandleMessage)), s),
								LastTime = original.From,
								Count = original.Count,
							});
							_finishedSubscriptions.Remove(transactionId);
						}

						return ([current], []);
					}
				}

				var build = await TrySubscribeBuildAsync(mdMsg, cancellationToken);
				if (build == null)
					return ([], [transactionId.CreateNotSupported()]);

				return ([build], []);
			}
			else
			{
				if (await InnerAdapter.IsCandlesSupportedAsync(mdMsg, cancellationToken))
				{
					_logReceiver.AddInfoLog("Origin arg: {0}", mdMsg.GetArg());

					var original = mdMsg.TypedClone();

					using (await _sync.LockAsync(cancellationToken))
					{
						_series.Add(transactionId, new SeriesInfo(original, original)
						{
							State = SeriesStates.Regular,
							LastTime = original.From,
							Count = original.Count,
						});
						_finishedSubscriptions.Remove(transactionId);
					}

					return ([mdMsg], []);
				}
				else
				{
					if (isLoadOnly)
						return ([], [transactionId.CreateNotSupported()]);

					var build = await TrySubscribeBuildAsync(mdMsg, cancellationToken);
					if (build == null)
						return ([], [transactionId.CreateNotSupported()]);

					return ([build], []);
				}
			}
		}
		else
		{
			var series = await TryRemoveSeries(mdMsg.OriginalTransactionId, cancellationToken, markFinished: false);
			if (series is null)
			{
				// A series that finished on its own has nothing left upstream to give up, and the adapter below no
				// longer knows its id, so the caller is answered here like for any finished subscription.
				if (await IsFinishedSubscriptionAsync(mdMsg.OriginalTransactionId, cancellationToken))
					return ([], [mdMsg.CreateResult()]);

				return ([mdMsg], []);
			}

			var extraOut = new List<Message>();

			var unsubscribe = series.Current.TypedClone();

			unsubscribe.OriginalTransactionId = unsubscribe.TransactionId;
			unsubscribe.TransactionId = transactionId;
			unsubscribe.IsSubscribe = false;

			if (series.LiveCandleTransactionId is long liveTxId)
			{
				var liveUnsub = series.Original.TypedClone();
				liveUnsub.OriginalTransactionId = liveTxId;
				liveUnsub.TransactionId = _idGenerator.GetNextId();
				liveUnsub.IsSubscribe = false;

				liveUnsub.LoopBack(_adapter);
				extraOut.Add(liveUnsub);
			}

			return ([unsubscribe], extraOut.ToArray());
		}
	}

	private async ValueTask<(SeriesInfo info, long originalId)> TryGetSeries(long id, CancellationToken cancellationToken)
	{
		using (await _sync.LockAsync(cancellationToken))
		{
			if (_replaceId.TryGetValue(id, out var originalId))
				id = originalId;
			else
				originalId = id;

			return (_series.TryGetValue(id), originalId);
		}
	}

	private async ValueTask<SeriesInfo> TryRemoveSeries(long id, CancellationToken cancellationToken, bool markFinished = true)
	{
		_logReceiver.AddDebugLog("Series removing {0}.", id);

		using (await _sync.LockAsync(cancellationToken))
		{
			if (!_series.TryGetAndRemove(id, out var series))
				return null;

			_replaceId.RemoveWhere(p => p.Value == id);

			// Trailing source messages of a series that finished on its own (count/To exhausted) must be
			// dropped; a user unsubscribe instead leaves later messages to pass through untouched.
			if (markFinished)
			{
				_finishedSubscriptions.Add(series.Id);
				_finishedSubscriptions.Add(series.Current.TransactionId);

				if (series.LiveCandleTransactionId is long liveCandleTransactionId)
					_finishedSubscriptions.Add(liveCandleTransactionId);
			}

			return series;
		}
	}

	private async ValueTask<bool> IsFinishedSubscriptionAsync(long id, CancellationToken cancellationToken)
	{
		using (await _sync.LockAsync(cancellationToken))
			return _finishedSubscriptions.Contains(id);
	}

	private async ValueTask<MarketDataMessage> TryCreateBuildSubscription(MarketDataMessage original, DateTime? lastTime, CancellationToken cancellationToken)
	{
		if (original == null)
			throw new ArgumentNullException(nameof(original));

		var buildFrom = await InnerAdapter.TryGetCandlesBuildFromAsync(original, _candleBuilderProvider, cancellationToken);

		if (buildFrom == null)
			return null;

		var current = new MarketDataMessage
		{
			DataType2 = buildFrom,
			From = lastTime,
			To = original.To,
			MaxDepth = original.MaxDepth,
			BuildField = original.BuildField,
			// Carry the volume-profile request onto the build subscription so the value
			// transform can emulate the trade side (the two-arg CopyTo below does not copy it).
			IsCalcVolumeProfile = original.IsCalcVolumeProfile,
			IsSubscribe = true,
		};

		original.CopyTo(current, false);

		_logReceiver.AddInfoLog("Build tf: {0}->{1}", buildFrom, original.GetArg());

		return current;
	}

	// A series can be built from a time frame the source offers, smaller than the series' own and dividing it exactly.
	private bool CanBuildFrom(TimeSpan source, TimeSpan target, TimeSpan[] offered)
		=> new[] { source }.FilterSmallerTimeFrames(target).Any() && (offered.Contains(source) || InnerAdapter.CheckTimeFrameByRequest);

	private async ValueTask<MarketDataMessage> TrySubscribeBuildAsync(MarketDataMessage original, CancellationToken cancellationToken)
	{
		var current = await TryCreateBuildSubscription(original, original.From, cancellationToken);

		if (current == null)
			return null;

		current.TransactionId = original.TransactionId;

		var series = new SeriesInfo(original.TypedClone(), current)
		{
			LastTime = current.From,
			Count = original.Count,
			Transform = CreateTransform(current),
			State = SeriesStates.Compress,
		};

		using (await _sync.LockAsync(cancellationToken))
		{
			_series.Add(original.TransactionId, series);
			_finishedSubscriptions.Remove(original.TransactionId);
			_finishedSubscriptions.Remove(current.TransactionId);
		}

		Buffer?.ProcessInMessage(current);
		return current;
	}

	private static ICandleBuilderValueTransform CreateTransform(MarketDataMessage current)
	{
		return CreateTransform(current.DataType2, current.BuildField, current.PriceStep, current.VolumeStep, current.IsCalcVolumeProfile);
	}

	private static ICandleBuilderValueTransform CreateTransform(DataType dataType, Level1Fields? field, decimal? priceStep, decimal? volStep, bool emulateSideFromSpread = false)
	{
		if (dataType == DataType.Ticks)
		{
			return new TickCandleBuilderValueTransform();
		}
		else if (dataType == DataType.MarketDepth)
		{
			var t = new QuoteCandleBuilderValueTransform(priceStep, volStep);

			if (field != null)
				t.Type = field.Value;

			return t;
		}
		else if (dataType == DataType.Level1)
		{
			var t = new Level1CandleBuilderValueTransform(priceStep, volStep);

			if (field != null)
				t.Type = field.Value;

			// A SpreadMiddle build carries no real trade side; when a volume profile is
			// requested, derive it from the spread-middle direction so the profile is not
			// side-less. No-op for the other Level1 build fields (they set side already).
			t.EmulateSideFromSpread = emulateSideFromSpread;

			return t;
		}
		else if (dataType == DataType.OrderLog)
		{
			var t = new OrderLogCandleBuilderValueTransform();

			if (field != null)
				t.Type = field.Value;

			return t;
		}
		else
			throw new ArgumentOutOfRangeException(nameof(dataType), dataType, LocalizedStrings.InvalidValue);
	}

	private async ValueTask<bool> ProcessCandleSubscriptionsAsync(CandleMessage candleMsg, Func<SeriesInfo, CandleMessage, List<Message>, CancellationToken, ValueTask> processor, List<Message> extraOut, CancellationToken cancellationToken)
	{
		// Historical replies can identify the request by OriginalTransactionId alone.
		var subscriptionIds = candleMsg.GetAnsweredSubscriptionIds();
		HashSet<long> newSubscriptionIds = null;

		foreach (var subscriptionId in subscriptionIds)
		{
			var (series, _) = await TryGetSeries(subscriptionId, cancellationToken);

			if (series == null)
			{
				if (await IsFinishedSubscriptionAsync(subscriptionId, cancellationToken))
				{
					newSubscriptionIds ??= [.. subscriptionIds];
					newSubscriptionIds.Remove(subscriptionId);
				}

				continue;
			}

			newSubscriptionIds ??= [.. subscriptionIds];

			newSubscriptionIds.Remove(subscriptionId);

			await processor(series, candleMsg, extraOut, cancellationToken);
		}

		if (newSubscriptionIds != null)
		{
			if (newSubscriptionIds.Count == 0)
				return true;

			candleMsg.SetSubscriptionIds([.. newSubscriptionIds]);
		}

		return false;
	}

	private async ValueTask ProcessTimeFrameCandleAsync(SeriesInfo series, CandleMessage candleMsg, List<Message> extraOut, CancellationToken cancellationToken)
	{
		switch (series.State)
		{
			case SeriesStates.Regular:
				await ProcessCandleAsync(series, candleMsg, extraOut, cancellationToken);
				break;

			case SeriesStates.SmallTimeFrame:
				if (series.Original.SecurityId == default)
					series = await GetSecuritySeriesAsync(series, candleMsg.SecurityId, cancellationToken);

				if (series.IsCountExhausted)
				{
					if (await TryRemoveSeries(series.Id, cancellationToken) is not null)
						extraOut.Add(new SubscriptionFinishedMessage { OriginalTransactionId = series.Original.TransactionId });

					break;
				}

				if (SendFinishedCandlesImmediatelly && series.LastTime > candleMsg.OpenTime)
					break;

				var compressor = series.BigTimeFrameCompressor;
				var candles = compressor.Process(candleMsg);

				foreach (var bigCandle in candles)
				{
					var resume = bigCandle.CloseTime;
					if (SendFinishedCandlesImmediatelly && candleMsg.State == CandleStates.Finished
						&& bigCandle.State != CandleStates.Finished)
					{
						// A finished last constituent covers the rest of the slot. There may be
						// no next open to flush it, particularly at the end of a historical replay.
						var (zone, time) = _candleBuilderProvider.ExchangeInfoProvider.GetCandleTime(series.Original);
						var end = series.Original.GetTimeFrame().ShiftCandleOpenTime(bigCandle.OpenTime, 1, zone, time);
						if (series.Current.GetTimeFrame().ShiftCandleOpenTime(candleMsg.OpenTime, 1, zone, time) == end)
						{
							bigCandle.State = CandleStates.Finished;
							resume = end;
							compressor.Reset();
						}
					}

					var isFinished = bigCandle.State == CandleStates.Finished;

					if (series.Current.IsFinishedOnly && !isFinished)
						continue;

					bigCandle.SetSubscriptionIds(subscriptionId: series.Id);
					bigCandle.Adapter = candleMsg.Adapter;
					bigCandle.LocalTime = candleMsg.LocalTime;

					if (isFinished)
					{
						series.LastTime = resume;

						if (series.Count != null)
						{
							if (series.IsCountExhausted)
								break;

							series.Count--;
						}
					}

					extraOut.Add(bigCandle.TypedClone());

					if (isFinished && await FinishIfCountExhaustedAsync(series, extraOut, cancellationToken))
						break;
				}

				break;

			default:
				break;
		}
	}

	// A series of every security builds each one's candles apart, from that security's own source candles.
	private async ValueTask<SeriesInfo> GetSecuritySeriesAsync(SeriesInfo series, SecurityId securityId, CancellationToken cancellationToken)
	{
		using (await _sync.LockAsync(cancellationToken))
		{
			return series.Child.SafeAdd(securityId, key =>
			{
				var original = series.Original.TypedClone();
				original.SecurityId = key;

				return new SeriesInfo(original, series.Current)
				{
					State = SeriesStates.SmallTimeFrame,
					BigTimeFrameCompressor = new BiggerTimeFrameCandleCompressor(original, _candleBuilderProvider.Get(typeof(TimeFrameCandleMessage)), series.Current.DataType2),
					LastTime = series.Original.From,
					Count = series.Original.Count,
				};
			});
		}
	}

	// A source asked for a count gives that many of its own candles, which make only part of the series' candles, so a
	// series asked for by count asks the source for the time its candles cover.
	private void AskForTheTimeOfCount(MarketDataMessage original, MarketDataMessage current)
	{
		if (original.Count is not long count)
			return;

		var timeFrame = original.GetTimeFrame();
		var (zone, time) = _candleBuilderProvider.ExchangeInfoProvider.GetCandleTime(original);

		if (original.From is DateTime from)
		{
			current.To ??= timeFrame.ShiftCandleOpenTime(timeFrame.GetCandleBounds(from, zone, time).Min, count, zone, time);
		}
		else
		{
			var end = original.To ?? _logReceiver.CurrentTime;

			current.From = timeFrame.ShiftCandleOpenTime(timeFrame.GetCandleBounds(end, zone, time).Min, -count, zone, time);
			current.To = end;
		}

		current.Count = null;
	}

	private async ValueTask UpgradeSubscriptionAsync(SeriesInfo series, SubscriptionResponseMessage response, SubscriptionFinishedMessage finish, List<Message> extraOut, CancellationToken cancellationToken)
	{
		if (series == null)
			throw new ArgumentNullException(nameof(series));

		async ValueTask FinishAsync()
		{
			if (await TryRemoveSeries(series.Id, cancellationToken) is null)
				return;

			if (response != null && !response.IsOk())
			{
				response = response.TypedClone();
				response.OriginalTransactionId = series.Original.TransactionId;
				extraOut.Add(response);
			}
			else
				extraOut.Add(new SubscriptionFinishedMessage { OriginalTransactionId = series.Original.TransactionId });
		}

		if (finish?.NextFrom != null)
			series.LastTime = finish.NextFrom;

		var original = series.Original;

		if (original.To != null && series.LastTime != null && original.To <= series.LastTime)
		{
			await FinishAsync();
			return;
		}

		if (original.Count != null && series.IsCountExhausted)
		{
			await FinishAsync();
			return;
		}

		switch (series.State)
		{
			case SeriesStates.Regular:
			{
				var isLoadOnly = series.Original.BuildMode == MarketDataBuildModes.Load;

				// upgrade to smaller tf only in case failed subscription
				if (response != null && original.DataType2.IsTFCandles && original.AllowBuildFromSmallerTimeFrame)
				{
					if (isLoadOnly)
					{
						await FinishAsync();
						return;
					}

					var smaller = (await InnerAdapter
						.GetTimeFramesAsync(original.SecurityId, series.LastTime, original.To)
						.ToArrayAsync(cancellationToken))
						.FilterSmallerTimeFrames(original.GetTimeFrame())
						.OrderByDescending()
						.FirstOr()?
						.TimeFrame();

					if (smaller is DataType s)
					{
						var newTransId = _idGenerator.GetNextId();

						var curr = series.Current = original.TypedClone();
						curr.DataType2 = s;
						curr.TransactionId = newTransId;
						AskForTheTimeOfCount(original, curr);

						series.BigTimeFrameCompressor = new BiggerTimeFrameCandleCompressor(original, _candleBuilderProvider.Get(typeof(TimeFrameCandleMessage)), s);
						series.State = SeriesStates.SmallTimeFrame;
						series.NonFinishedCandle = null;

						using (await _sync.LockAsync(cancellationToken))
							_replaceId.Add(curr.TransactionId, series.Id);

						_logReceiver.AddInfoLog("Series smaller tf: ids {0}->{1}", original.TransactionId, newTransId);

						// loopback
						curr.LoopBack(_adapter);
						extraOut.Add(curr);

						return;
					}
				}

				if (response == null && isLoadOnly)
				{
					await FinishAsync();
					return;
				}

				series.State = SeriesStates.Compress;
				break;
			}
			case SeriesStates.SmallTimeFrame:
			{
				var isAll = original.SecurityId == default;

				SeriesInfo[] parts;

				using (await _sync.LockAsync(cancellationToken))
					parts = isAll ? [.. series.Child.Values] : [series];

				foreach (var part in parts)
				{
					var partial = part.BigTimeFrameCompressor?.CurrentCandle;

					if (partial != null && partial.State != CandleStates.Finished)
					{
						partial = partial.TypedClone();
						partial.State = CandleStates.Finished;
						partial.Adapter = finish?.Adapter;
						partial.LocalTime = finish?.LocalTime ?? partial.LocalTime;

						// Resume after the full big-timeframe slot, not after the last data point of the
						// partial candle, so the build continuation does not re-cover the flushed slot.
						var (zone, time) = _candleBuilderProvider.ExchangeInfoProvider.GetCandleTime(part.Original);
						part.LastTime = original.GetTimeFrame().ShiftCandleOpenTime(partial.OpenTime, 1, zone, time);

						await RaiseNewOutCandleAsync(part, partial, extraOut, cancellationToken);

						if (await FinishIfCountExhaustedAsync(part, extraOut, cancellationToken))
							return;
					}

					part.BigTimeFrameCompressor = null;
					part.State = SeriesStates.Compress;
				}

				// the build goes on from where the earliest security stopped, each one skipping what it has already built
				if (isAll && parts.Length > 0)
					series.LastTime = parts.Min(c => c.LastTime);

				series.BigTimeFrameCompressor = null;
				series.State = SeriesStates.Compress;

				break;
			}
			case SeriesStates.Compress:
			{
				await FinishAsync();
				return;
			}
			default:
				throw new ArgumentOutOfRangeException(nameof(series), series.State, LocalizedStrings.InvalidValue);
		}

		if (series.State != SeriesStates.Compress)
			throw new InvalidOperationException(series.State.ToString());

		series.NonFinishedCandle = null;

		var current = await TryCreateBuildSubscription(original, series.LastTime, cancellationToken);

		if (current == null)
		{
			await FinishAsync();
			return;
		}

		current.TransactionId = _idGenerator.GetNextId();

		using (await _sync.LockAsync(cancellationToken))
			_replaceId.Add(current.TransactionId, series.Id);

		_logReceiver.AddInfoLog("Series compress: ids {0}->{1}", original.TransactionId, current.TransactionId);

		series.Transform = CreateTransform(current);
		series.Current = current;

		using (await _sync.LockAsync(cancellationToken))
		{
			foreach (var child in series.Child.Values)
			{
				child.Transform = CreateTransform(current);
				child.Current = current;
			}
		}

		// loopback
		current.LoopBack(_adapter);
		extraOut.Add(current);

		// also send a live candle subscription so the adapter can provide live finished candles
		if (!original.IsHistoryOnly())
		{
			var liveCandleSub = original.TypedClone();
			liveCandleSub.TransactionId = _idGenerator.GetNextId();
			liveCandleSub.From = series.LastTime;
			liveCandleSub.IsFinishedOnly = true;

			using (await _sync.LockAsync(cancellationToken))
			{
				_replaceId.Add(liveCandleSub.TransactionId, series.Id);
				series.LiveCandleTransactionId = liveCandleSub.TransactionId;
			}

			liveCandleSub.LoopBack(_adapter);
			extraOut.Add(liveCandleSub);
		}
	}

	private async ValueTask ProcessCandleAsync(SeriesInfo info, CandleMessage candleMsg, List<Message> extraOut, CancellationToken cancellationToken)
	{
		if (info.Original.To is DateTime to && to < candleMsg.OpenTime)
		{
			if (await TryRemoveSeries(info.Id, cancellationToken) is not null)
				extraOut.Add(new SubscriptionFinishedMessage { OriginalTransactionId = info.Original.TransactionId });

			return;
		}

		if (info.LastTime != null && info.LastTime > candleMsg.OpenTime)
			return;

		if (info.IsCountExhausted)
		{
			if (await TryRemoveSeries(info.Id, cancellationToken) is not null)
				extraOut.Add(new SubscriptionFinishedMessage { OriginalTransactionId = info.Original.TransactionId });

			return;
		}

		// A finished time-frame bar covers its whole interval, even when the exchange reports the close
		// in milliseconds and the requested end is one tick before the next open. There is no tail
		// to rebuild from trades after this bar, and a bounded request will not receive another open.
		var coversEnd = info.Original.To is { } end && candleMsg is TimeFrameCandleMessage { State: CandleStates.Finished }
			&& end - candleMsg.OpenTime < info.Original.GetTimeFrame();
		info.LastTime = coversEnd ? info.Original.To : candleMsg.OpenTime;

		if (info.NonFinishedCandle is CandleMessage nonFinished)
		{
			if (nonFinished.OpenTime < candleMsg.OpenTime)
			{
				nonFinished.State = CandleStates.Finished;
				nonFinished.LocalTime = candleMsg.LocalTime;
				await RaiseNewOutCandleAsync(info, nonFinished, extraOut, cancellationToken);
				info.NonFinishedCandle = null;

				if (await FinishIfCountExhaustedAsync(info, extraOut, cancellationToken))
					return;
			}
			else if (candleMsg.State == CandleStates.Finished)
				info.NonFinishedCandle = null;
		}

		candleMsg = _cloneOutCandles ? candleMsg.TypedClone() : candleMsg;

		if (candleMsg.Type == MessageTypes.CandleTimeFrame && !SendFinishedCandlesImmediatelly && !coversEnd)
		{
			// make all incoming candles as Active until next come
			candleMsg.State = CandleStates.Active;
		}

		if (!info.Current.IsFinishedOnly || candleMsg.State == CandleStates.Finished)
		{
			await RaiseNewOutCandleAsync(info, candleMsg, extraOut, cancellationToken);

			if (await FinishIfCountExhaustedAsync(info, extraOut, cancellationToken))
				return;
		}

		if (candleMsg.State != CandleStates.Finished)
			info.NonFinishedCandle = candleMsg.TypedClone();
	}

	private async ValueTask<bool> ProcessValueAsync(ISubscriptionIdMessage message, List<Message> extraOut, CancellationToken cancellationToken)
	{
		var subscriptionIds = message.GetSubscriptionIds();

		HashSet<long> newSubscriptionIds = null;

		foreach (var id in subscriptionIds)
		{
			var (series, subscriptionId) = await TryGetSeries(id, cancellationToken);

			if (series == null)
			{
				if (await IsFinishedSubscriptionAsync(id, cancellationToken))
				{
					newSubscriptionIds ??= [.. subscriptionIds];
					newSubscriptionIds.Remove(id);
				}

				continue;
			}

			newSubscriptionIds ??= [.. subscriptionIds];

			newSubscriptionIds.Remove(id);

			var isAll = series.Original.SecurityId == default;

			if (isAll)
			{
				using (await _sync.LockAsync(cancellationToken))
				{
					series = series.Child.SafeAdd(((ISecurityIdMessage)message).SecurityId, key =>
					{
						_logReceiver.AddDebugLog("New ALL candle-map: {0}/{1} TrId={2}", key, series.Original.DataType2, series.Original.TransactionId);

						var childOriginal = series.Original.TypedClone();
						childOriginal.SecurityId = key;

						return new SeriesInfo(childOriginal, series.Current)
						{
							LastTime = series.Original.From,
							Count = series.Original.Count,
							Transform = CreateTransform(series.Current),
							State = SeriesStates.Compress,
						};
					});
				}
			}

			var transform = series.Transform;

			if (transform?.Process((Message)message) != true)
				continue;

			var time = transform.Time;
			var origin = series.Original;

			if (origin.To != null && origin.To.Value < time)
			{
				if (await TryRemoveSeries(subscriptionId, cancellationToken) is not null)
					extraOut.Add(new SubscriptionFinishedMessage { OriginalTransactionId = origin.TransactionId });

				continue;
			}

			if (series.LastTime != null && series.LastTime.Value > time)
				continue;

			if (series.IsCountExhausted)
			{
				if (await TryRemoveSeries(subscriptionId, cancellationToken) is not null)
					extraOut.Add(new SubscriptionFinishedMessage { OriginalTransactionId = origin.TransactionId });

				continue;
			}

			series.LastTime = time;

			var builder = _candleBuilderProvider.Get(origin.DataType2.MessageType);

			var result = builder.Process(series, transform);

			foreach (var candleMessage in result)
			{
				if (series.Original.IsFinishedOnly && candleMessage.State != CandleStates.Finished)
					continue;

				await RaiseNewOutCandleAsync(series, candleMessage.TypedClone(), extraOut, cancellationToken);

				if (await FinishIfCountExhaustedAsync(series, extraOut, cancellationToken))
					break;
			}
		}

		if (newSubscriptionIds != null)
		{
			if (newSubscriptionIds.Count == 0)
				return true;

			message.SetSubscriptionIds([.. newSubscriptionIds]);
		}

		return false;
	}

	private async ValueTask<bool> FinishIfCountExhaustedAsync(SeriesInfo info, List<Message> extraOut, CancellationToken cancellationToken)
	{
		if (!info.IsCountExhausted)
			return false;

		if (await TryRemoveSeries(info.Id, cancellationToken) is not null)
			extraOut.Add(new SubscriptionFinishedMessage { OriginalTransactionId = info.Original.TransactionId });

		return true;
	}

	private static ValueTask RaiseNewOutCandleAsync(SeriesInfo info, CandleMessage candleMsg, List<Message> extraOut, CancellationToken cancellationToken)
	{
		candleMsg.OriginalTransactionId = info.Id;
		candleMsg.SetSubscriptionIds(subscriptionId: info.Id);

		if (candleMsg.State == CandleStates.Finished)
		{
			if (info.Count != null)
				info.Count--;
		}

		extraOut.Add(candleMsg);
		return default;
	}
}
