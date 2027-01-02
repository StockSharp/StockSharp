namespace StockSharp.Tests;

using System.Collections.Concurrent;

[TestClass]
public class AsyncExtensionsTests : BaseTestClass
{
	private sealed class TestConnector : Connector
	{
		public TestConnector()
			: base(new InMemorySecurityStorage(), new InMemoryPositionStorage(), new InMemoryExchangeInfoProvider(), initChannels: false)
		{
			InMessageChannel = new PassThroughMessageChannel();
			OutMessageChannel = new PassThroughMessageChannel();
			TimeChange = false;
		}

		/// <summary>
		/// The steps of a release, the way a connector derived from <see cref="Connector"/> takes part in it.
		/// </summary>
		public List<string> Released { get; } = [];

		/// <summary>
		/// What the connector put into its incoming channel, in order.
		/// </summary>
		public List<MessageTypes> Sent { get; } = [];

		public void RecordWhatIsSent()
			=> InMessageChannel.NewOutMessageAsync += (message, _) =>
			{
				Sent.Add(message.Type);
				return default;
			};

		protected override async ValueTask DisposeManagedAsync()
		{
			Released.Add("before the connector");
			await base.DisposeManagedAsync();
			Released.Add("after the connector");
		}
	}

	private class MockAdapter : MessageAdapter
	{
		private readonly TaskCompletionSource<long> _subscriptionStarted = AsyncHelper.CreateTaskCompletionSource<long>();

		public ConcurrentQueue<Message> SentMessages { get; } = [];
		public Dictionary<long, MarketDataMessage> ActiveSubscriptions { get; } = [];
		public Dictionary<long, OrderRegisterMessage> ActiveOrders { get; } = [];
		public long LastSubscribedId { get; private set; }
		public long LastOrderTransactionId { get; private set; }
		public OrderCancelMessage LastCancelMessage { get; private set; }

		public override bool UseInChannel => false;
		public override bool UseOutChannel => false;

		public MockAdapter(IdGenerator transactionIdGenerator) : base(transactionIdGenerator)
		{
			this.AddMarketDataSupport();
			this.AddTransactionalSupport();

			this.AddSupportedMarketDataType(DataType.Level1);
		}

		public override bool IsAllDownloadingSupported(DataType dataType)
			=> dataType == DataType.Securities || dataType == DataType.Transactions;

		public Task<long> WaitForSubscriptionStarted(CancellationToken cancellationToken)
			=> _subscriptionStarted.Task.WithCancellation(cancellationToken);

		protected override async ValueTask OnSendInMessageAsync(Message message, CancellationToken cancellationToken)
		{
			SentMessages.Enqueue(message);

			switch (message.Type)
			{
				case MessageTypes.Connect:
				{
					await SendOutMessageAsync(new ConnectMessage(), cancellationToken);
					break;
				}

				case MessageTypes.Disconnect:
				{
					await SendOutMessageAsync(new DisconnectMessage(), cancellationToken);
					break;
				}

				case MessageTypes.MarketData:
				{
					var mdMsg = (MarketDataMessage)message;

					if (mdMsg.IsSubscribe)
					{
						// ack subscribe
						await SendOutMessageAsync(mdMsg.CreateResponse(), cancellationToken);

						ActiveSubscriptions[mdMsg.TransactionId] = mdMsg;
						LastSubscribedId = mdMsg.TransactionId;

						// For historical subscriptions, send result AFTER data is sent
						// For live subscriptions, send result now to start receiving
						if (mdMsg.To == null)
							await SendSubscriptionResultAsync(mdMsg, cancellationToken);

						_subscriptionStarted.TrySetResult(mdMsg.TransactionId);
					}
					else
					{
						ActiveSubscriptions.Remove(mdMsg.OriginalTransactionId);
						// ack unsubscribe
						await SendOutMessageAsync(mdMsg.CreateResponse(), cancellationToken);
					}

					break;
				}

				case MessageTypes.OrderRegister:
				{
					var regMsg = (OrderRegisterMessage)message;
					ActiveOrders[regMsg.TransactionId] = regMsg;
					LastOrderTransactionId = regMsg.TransactionId;
					// Don't auto-respond - let tests control responses via SimulateOrderExecution
					break;
				}

				case MessageTypes.OrderCancel:
				{
					LastCancelMessage = (OrderCancelMessage)message;
					break;
				}

				case MessageTypes.OrderStatus:
				{
					// Ack order status subscription (required for OrderReceived events)
					var osm = (OrderStatusMessage)message;
					if (osm.IsSubscribe)
					{
						await SendOutMessageAsync(osm.CreateResponse(), cancellationToken);
						await SendOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = osm.TransactionId }, cancellationToken);
					}
					break;
				}

				case MessageTypes.Reset:
				{
					ActiveSubscriptions.Clear();
					ActiveOrders.Clear();
					break;
				}
			}
		}

		public async ValueTask SimulateData(long subscriptionId, Message data, CancellationToken cancellationToken)
		{
			if (data is IOriginalTransactionIdMessage origMsg)
				origMsg.OriginalTransactionId = subscriptionId;
			if (data is ISubscriptionIdMessage subIdMsg)
				subIdMsg.SubscriptionId = subscriptionId;

			await SendOutMessageAsync(data, cancellationToken);
		}

		public async ValueTask FinishHistoricalSubscription(long subscriptionId, CancellationToken cancellationToken)
		{
			if (ActiveSubscriptions.TryGetValue(subscriptionId, out var mdMsg))
				await SendOutMessageAsync(mdMsg.CreateResult(), cancellationToken);
		}

		public async ValueTask SimulateOrderExecution(long origTransId, CancellationToken cancellationToken, OrderStates? state = null, long? orderId = null,
			decimal? tradePrice = null, decimal? tradeVolume = null, long? tradeId = null, Exception error = null)
		{
			var exec = new ExecutionMessage
			{
				DataTypeEx = DataType.Transactions,
				OriginalTransactionId = origTransId,
				OrderId = orderId,
				OrderState = state,
				TradePrice = tradePrice,
				TradeVolume = tradeVolume,
				TradeId = tradeId,
				Error = error,
				HasOrderInfo = state != null || orderId != null || error != null,
				ServerTime = DateTime.UtcNow,
			};

			if (ActiveOrders.TryGetValue(origTransId, out var regMsg))
				exec.SecurityId = regMsg.SecurityId;

			await SendOutMessageAsync(exec, cancellationToken);
		}
	}

	private class MockAsyncAdapter : HistoricalMessageAdapter
	{
		public ConcurrentQueue<Message> SentMessages { get; } = [];
		public Dictionary<long, MarketDataMessage> ActiveSubscriptions { get; } = [];
		public long LastSubscribedId { get; private set; }

		public override bool UseInChannel => false;
		public override bool UseOutChannel => false;

		public MockAsyncAdapter(IdGenerator transactionIdGenerator) : base(transactionIdGenerator)
		{
			this.AddMarketDataSupport();
			this.AddTransactionalSupport();

			this.AddSupportedMarketDataType(DataType.Level1);
		}

		protected override async ValueTask ConnectAsync(ConnectMessage connectMsg, CancellationToken cancellationToken)
		{
			await SendOutMessageAsync(new ConnectMessage(), cancellationToken);
		}

		protected override async ValueTask DisconnectAsync(DisconnectMessage disconnectMsg, CancellationToken cancellationToken)
		{
			await SendOutMessageAsync(new DisconnectMessage(), cancellationToken);
		}

		protected override async ValueTask OnLevel1SubscriptionAsync(MarketDataMessage mdMsg, CancellationToken cancellationToken)
		{
			SentMessages.Enqueue(mdMsg);

			if (mdMsg.IsSubscribe)
			{
				await SendSubscriptionReplyAsync(mdMsg.TransactionId, cancellationToken);

				ActiveSubscriptions[mdMsg.TransactionId] = mdMsg;
				LastSubscribedId = mdMsg.TransactionId;

				// For historical subscriptions, send result AFTER data is sent
				// For live subscriptions, send result now to start receiving
				if (mdMsg.To == null)
					await SendSubscriptionResultAsync(mdMsg, cancellationToken);
			}
			else
			{
				ActiveSubscriptions.Remove(mdMsg.OriginalTransactionId);
				await SendSubscriptionReplyAsync(mdMsg.OriginalTransactionId, cancellationToken);
			}
		}

		public async ValueTask SimulateData(long subscriptionId, Message data, CancellationToken cancellationToken)
		{
			if (data is IOriginalTransactionIdMessage origMsg)
				origMsg.OriginalTransactionId = subscriptionId;
			if (data is ISubscriptionIdMessage subIdMsg)
				subIdMsg.SubscriptionId = subscriptionId;
			await SendOutMessageAsync(data, cancellationToken);
		}

		public async ValueTask FinishHistoricalSubscription(long subscriptionId, CancellationToken cancellationToken)
		{
			if (ActiveSubscriptions.TryGetValue(subscriptionId, out var mdMsg))
				await SendOutMessageAsync(mdMsg.CreateResult(), cancellationToken);
		}

		public override ValueTask<IMessageAdapter> CloneAsync(CancellationToken cancellationToken)
			=> new(new MockAsyncAdapter(TransactionIdGenerator));
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Connector_ConnectAsync()
	{
		using var connector = new TestConnector();
		var adapter = new MockAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);
		AreEqual(ConnectionStates.Connected, connector.ConnectionState);

		await connector.DisconnectAsync(CancellationToken);
		AreEqual(ConnectionStates.Disconnected, connector.ConnectionState);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Adapter_ConnectAsync()
	{
		var adapter = new MockAdapter(new IncrementalIdGenerator());

		await adapter.ConnectAsync(CancellationToken);

		var connectMessages = adapter.SentMessages.OfType<ConnectMessage>().ToArray();
		HasCount(1, connectMessages);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Connector_RegisterOrder_Basic()
	{
		using var connector = new TestConnector();
		var adapter = new MockAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);

		var security = new Security { Id = "AAPL@TEST" };
		await connector.SendOutMessageAsync(security.ToMessage(), CancellationToken);

		var order = new Order
		{
			Security = security,
			Portfolio = new Portfolio { Name = "Test" },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		// Track events
		var orderReceived = new List<Order>();
		connector.OrderReceived += (_, o) => orderReceived.Add(o);

		// Register order
		connector.RegisterOrder(order);

		// Wait for Pending state
		await Helper.WaitUntilAsync(() => order.State != OrderStates.None, CancellationToken);

		AreEqual(OrderStates.Pending, order.State);
		AreNotEqual(0L, order.TransactionId);

		// Simulate acceptance
		await adapter.SimulateOrderExecution(order.TransactionId, CancellationToken, OrderStates.Active, orderId: 123);

		// Wait for Active state
		await Helper.WaitUntilAsync(() => order.State == OrderStates.Active, CancellationToken);

		AreEqual(OrderStates.Active, order.State);
		AreEqual(123L, order.Id);

		// Wait for the event handlers to catch up with both updates
		await Helper.WaitUntilAsync(() => orderReceived.Count >= 2, CancellationToken);

		// OrderReceived fires once per real order update:
		// None->Pending (registration) + Pending->Active = 2.
		orderReceived.Count.AssertEqual(2);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Adapter_Subscription_Live_SyncAdapter()
	{
		var adapter = new MockAdapter(new IncrementalIdGenerator());

		await adapter.ConnectAsync(CancellationToken);

		var subMsg = new MarketDataMessage
		{
			TransactionId = adapter.TransactionIdGenerator.GetNextId(),
			DataType2 = DataType.Level1,
			IsSubscribe = true,
			SecurityId = new SecurityId { SecurityCode = "SBER", BoardCode = "TQBR" },
		};

		ConcurrentQueue<Level1ChangeMessage> got = [];
		using var enumCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
		var baseTime = new DateTime(2025, 1, 1, 10, 0, 0).UtcKind();
		var expectedTimes = Enumerable.Range(0, 3).Select(i => baseTime.AddMinutes(i)).ToArray();

		async Task EnumerateAsync()
		{
			try
			{
				await foreach (var l1 in adapter.SubscribeAsync<Level1ChangeMessage>(subMsg).WithCancellation(enumCts.Token))
					got.Enqueue(l1);
			}
			catch (OperationCanceledException) when (enumCts.IsCancellationRequested) { }
		}

		var enumerating = EnumerateAsync();
		long id;

		try
		{
			id = await adapter.WaitForSubscriptionStarted(CancellationToken);
			id.AssertEqual(subMsg.TransactionId);

			for (var i = 0; i < expectedTimes.Length; i++)
			{
				var l1 = new Level1ChangeMessage { ServerTime = expectedTimes[i] };
				await adapter.SimulateData(id, l1, CancellationToken);
			}

			await Helper.WaitUntilAsync(() => got.Count >= expectedTimes.Length, CancellationToken);
		}
		finally
		{
			enumCts.Cancel();

			using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
			var completedTask = await Task.WhenAny(enumerating, Task.Delay(Timeout.Infinite, cleanupCts.Token));

			(completedTask == enumerating).AssertTrue(
				"Live adapter subscription enumeration should stop promptly after cancellation");

			await enumerating;
		}

		var received = got.ToArray();
		HasCount(3, received);
		received.Select(m => m.ServerTime).SequenceEqual(expectedTimes)
			.AssertTrue("Live adapter subscription should preserve message order without duplicates");

		await Helper.WaitUntilAsync(
			() => adapter.SentMessages.OfType<MarketDataMessage>().Any(m => !m.IsSubscribe && m.OriginalTransactionId == id),
			CancellationToken);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Adapter_Subscription_History_SyncAdapter()
	{
		var adapter = new MockAdapter(new IncrementalIdGenerator());
		await adapter.ConnectAsync(CancellationToken);

		var subMsg = new MarketDataMessage
		{
			TransactionId = adapter.TransactionIdGenerator.GetNextId(),
			DataType2 = DataType.Level1,
			IsSubscribe = true,
			SecurityId = new SecurityId { SecurityCode = "SBER", BoardCode = "TQBR" },
			From = DateTime.UtcNow.AddDays(-2),
			To = DateTime.UtcNow.AddDays(-1),
		};

		var got = new List<Level1ChangeMessage>();
		var baseTime = new DateTime(2025, 1, 2, 10, 0, 0).UtcKind();
		var expectedTimes = Enumerable.Range(0, 2).Select(i => baseTime.AddMinutes(i)).ToArray();

		var run = Task.Run(async () =>
		{
			await foreach (var l1 in adapter.SubscribeAsync<Level1ChangeMessage>(subMsg).WithCancellation(CancellationToken))
				got.Add(l1);
		}, CancellationToken);

		var id = await adapter.WaitForSubscriptionStarted(CancellationToken);
		id.AssertEqual(subMsg.TransactionId);

		for (var i = 0; i < 2; i++)
		{
			var l1 = new Level1ChangeMessage { ServerTime = expectedTimes[i] };
			await adapter.SimulateData(id, l1, CancellationToken);
		}

		await adapter.FinishHistoricalSubscription(id, CancellationToken);
		await run.WithCancellation(CancellationToken);

		HasCount(2, got);
		got.Select(m => m.ServerTime).SequenceEqual(expectedTimes)
			.AssertTrue("Historical adapter subscription should preserve message order without duplicates");
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Subscription_Live_SyncAdapter()
	{
		using var connector = new TestConnector();
		var adapter = new MockAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);

		var sub = new Subscription(DataType.Level1);

		var got = new List<Level1ChangeMessage>();
		using var enumCts = new CancellationTokenSource();
		var baseTime = new DateTime(2025, 1, 3, 10, 0, 0).UtcKind();
		var expectedTimes = Enumerable.Range(0, 3).Select(i => baseTime.AddMinutes(i)).ToArray();

		var started = AsyncHelper.CreateTaskCompletionSource<bool>();
		connector.SubscriptionStarted += s => { if (ReferenceEquals(s, sub)) started.TrySetResult(true); };

		var enumerating = Task.Run(async () =>
		{
			try
			{
				await foreach (var l1 in connector.SubscribeAsync<Level1ChangeMessage>(sub).WithCancellation(enumCts.Token))
					got.Add(l1);
			}
			catch (OperationCanceledException) when (enumCts.IsCancellationRequested) { }
		}, CancellationToken);

		// Wait until subscription is started (online message received)
		await started.Task.WithCancellation(CancellationToken);

		// Wait until enumeration reached the adapter
		await Helper.WaitUntilAsync(() => adapter.LastSubscribedId != 0, CancellationToken);

		var id = adapter.LastSubscribedId;

		for (var i = 0; i < 3; i++)
		{
			var l1 = new Level1ChangeMessage { ServerTime = expectedTimes[i] };
			await adapter.SimulateData(id, l1, CancellationToken);
		}

		await Helper.WaitUntilAsync(() => got.Count >= expectedTimes.Length, CancellationToken);

		await Task.Delay(100, CancellationToken);
		enumCts.Cancel();
		await enumerating.WithCancellation(CancellationToken);

		HasCount(3, got);
		got.Select(m => m.ServerTime).SequenceEqual(expectedTimes)
			.AssertTrue("Live connector subscription should preserve message order without duplicates");

		await Helper.WaitUntilAsync(
			() => adapter.SentMessages.OfType<MarketDataMessage>().Any(m => !m.IsSubscribe && m.OriginalTransactionId == id),
			CancellationToken);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Subscription_History_SyncAdapter()
	{
		using var connector = new TestConnector();
		var adapter = new MockAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);

		var sub = new Subscription(DataType.Level1)
		{
			From = DateTime.UtcNow.AddDays(-2),
			To = DateTime.UtcNow.AddDays(-1),
		};

		var got = new List<Level1ChangeMessage>();

		var enumerating = Task.Run(async () =>
		{
			await foreach (var l1 in connector.SubscribeAsync<Level1ChangeMessage>(sub).WithCancellation(CancellationToken))
			{
				got.Add(l1);
			}
		}, CancellationToken);

		// Wait for subscription to be processed
		await Helper.WaitUntilAsync(() => adapter.ActiveSubscriptions.Count > 0, CancellationToken);

		var id = adapter.LastSubscribedId;

		for (var i = 0; i < 2; i++)
		{
			var l1 = new Level1ChangeMessage { ServerTime = DateTime.UtcNow.AddDays(-1).AddMinutes(i) };
			await adapter.SimulateData(id, l1, CancellationToken);
		}

		// Finish historical subscription after sending all data
		await adapter.FinishHistoricalSubscription(id, CancellationToken);

		await enumerating.WithCancellation(CancellationToken);

		HasCount(2, got);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Subscription_Live_AsyncAdapter()
	{
		using var connector = new TestConnector();
		var adapter = new MockAsyncAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);

		var sub = new Subscription(DataType.Level1);

		var got = new List<Level1ChangeMessage>();
		using var enumCts = new CancellationTokenSource();
		var baseTime = new DateTime(2025, 1, 4, 10, 0, 0).UtcKind();
		var expectedTimes = Enumerable.Range(0, 3).Select(i => baseTime.AddMinutes(i)).ToArray();

		var started = AsyncHelper.CreateTaskCompletionSource<bool>();
		connector.SubscriptionStarted += s => { if (ReferenceEquals(s, sub)) started.TrySetResult(true); };

		var enumerating = Task.Run(async () =>
		{
			try
			{
				await foreach (var l1 in connector.SubscribeAsync<Level1ChangeMessage>(sub).WithCancellation(enumCts.Token))
					got.Add(l1);
			}
			catch (OperationCanceledException) when (enumCts.IsCancellationRequested) { }
		}, CancellationToken);

		// Wait until subscription is started (online message received)
		await started.Task.WithCancellation(CancellationToken);

		// Wait until enumeration reached the adapter
		await Helper.WaitUntilAsync(() => adapter.LastSubscribedId != 0, CancellationToken);

		var id = adapter.LastSubscribedId;

		for (var i = 0; i < 3; i++)
		{
			var l1 = new Level1ChangeMessage { ServerTime = expectedTimes[i] };
			await adapter.SimulateData(id, l1, CancellationToken);
		}

		await Helper.WaitUntilAsync(() => got.Count >= expectedTimes.Length, CancellationToken);

		await Task.Delay(100, CancellationToken);
		enumCts.Cancel();
		await enumerating.WithCancellation(CancellationToken);

		HasCount(3, got);
		got.Select(m => m.ServerTime).SequenceEqual(expectedTimes)
			.AssertTrue("Live async-adapter subscription should preserve message order without duplicates");
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Subscription_History_AsyncAdapter()
	{
		using var connector = new TestConnector();
		var adapter = new MockAsyncAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);

		var sub = new Subscription(DataType.Level1)
		{
			From = DateTime.UtcNow.AddDays(-2),
			To = DateTime.UtcNow.AddDays(-1),
		};

		var got = new List<Level1ChangeMessage>();
		var baseTime = new DateTime(2025, 1, 5, 10, 0, 0).UtcKind();
		var expectedTimes = Enumerable.Range(0, 2).Select(i => baseTime.AddMinutes(i)).ToArray();

		var enumerating = Task.Run(async () =>
		{
			await foreach (var l1 in connector.SubscribeAsync<Level1ChangeMessage>(sub).WithCancellation(CancellationToken))
				got.Add(l1);
		}, CancellationToken);

		// Wait for subscription to be processed
		await Helper.WaitUntilAsync(() => adapter.ActiveSubscriptions.Count > 0, CancellationToken);

		var id = adapter.LastSubscribedId;

		for (var i = 0; i < 2; i++)
		{
			var l1 = new Level1ChangeMessage { ServerTime = expectedTimes[i] };
			await adapter.SimulateData(id, l1, CancellationToken);
		}

		// Finish historical subscription after sending all data
		await adapter.FinishHistoricalSubscription(id, CancellationToken);

		await enumerating.WithCancellation(CancellationToken);

		HasCount(2, got);
		got.Select(m => m.ServerTime).SequenceEqual(expectedTimes)
			.AssertTrue("Historical async-adapter subscription should preserve message order without duplicates");
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Subscription_Lifecycle()
	{
		using var connector = new TestConnector();
		var adapter = new MockAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);

		var sub = new Subscription(DataType.Level1);

		var started = AsyncHelper.CreateTaskCompletionSource<bool>();
		connector.SubscriptionStarted += s => { if (ReferenceEquals(s, sub)) started.TrySetResult(true); };

		using var runCts = new CancellationTokenSource();
		var run = connector.SubscribeAsync(sub, runCts.Token).AsTask();

		await started.Task.WithCancellation(CancellationToken);

		var id = adapter.LastSubscribedId;
		AreNotEqual(0L, id);

		// cancel -> triggers UnSubscribe and completes after stop
		runCts.Cancel();
		await run.WithCancellation(CancellationToken);

		adapter.SentMessages.OfType<MarketDataMessage>().Count(m => !m.IsSubscribe && m.OriginalTransactionId == id).AssertEqual(1);
	}

	/// <summary>
	/// Emits data the way the shipped connectors do: tagged with <see cref="IOriginalTransactionIdMessage.OriginalTransactionId"/>
	/// and nothing else.
	/// </summary>
	private class OriginalTransactionIdAdapter : MessageAdapter
	{
		public const int CandleCount = 5;

		public override bool UseInChannel => false;
		public override bool UseOutChannel => false;

		public OriginalTransactionIdAdapter(IdGenerator transactionIdGenerator)
			: base(transactionIdGenerator)
		{
			this.AddMarketDataSupport();
			this.AddSupportedMarketDataType(DataType.CandleTimeFrame);
			this.AddSupportedCandleTimeFrames([TimeSpan.FromMinutes(5)]);
		}

		protected override async ValueTask OnSendInMessageAsync(Message message, CancellationToken cancellationToken)
		{
			switch (message.Type)
			{
				case MessageTypes.Connect:
					await SendOutMessageAsync(new ConnectMessage(), cancellationToken);
					break;

				case MessageTypes.Disconnect:
					await SendOutMessageAsync(new DisconnectMessage(), cancellationToken);
					break;

				case MessageTypes.MarketData:
				{
					var mdMsg = (MarketDataMessage)message;

					await SendOutMessageAsync(mdMsg.CreateResponse(), cancellationToken);

					if (mdMsg.IsSubscribe)
					{
						var time = mdMsg.From ?? DateTime.UtcNow;

						for (var i = 0; i < CandleCount; i++)
						{
							await SendOutMessageAsync(new TimeFrameCandleMessage
							{
								OpenPrice = 100,
								HighPrice = 101,
								LowPrice = 99,
								ClosePrice = 100.5m,
								TotalVolume = 1000,
								OpenTime = time.AddMinutes(5 * i),
								State = CandleStates.Finished,

								// Exactly how every shipped connector tags what it sends out.
								OriginalTransactionId = mdMsg.TransactionId,
							}, cancellationToken);
						}

						await SendSubscriptionResultAsync(mdMsg, cancellationToken);
					}

					break;
				}
			}
		}
	}

	/// <summary>
	/// Data tagged only with the original transaction id must reach the caller.
	/// </summary>
	/// <remarks>
	/// Every connector in the Connectors repository tags outgoing data this way and leaves
	/// <see cref="ISubscriptionIdMessage.SubscriptionIds"/> alone; the identifiers are filled in later by
	/// <see cref="BasketMessageAdapter"/>. Nothing fills them when an adapter is driven directly, which is
	/// exactly what these helpers are for, so a filter that looks only at the subscription identifiers
	/// silently discards every message and hands back nothing but the finish.
	/// </remarks>
	[TestMethod]
	public async Task SubscribeAsync_DataTaggedByOriginalTransactionId_IsDelivered()
	{
		var adapter = new OriginalTransactionIdAdapter(new IncrementalIdGenerator());

		var subscription = new MarketDataMessage
		{
			DataType2 = TimeSpan.FromMinutes(5).TimeFrame(),
			SecurityId = new() { SecurityCode = "TEST", BoardCode = "TEST" },
			From = new DateTime(2026, 1, 2, 14, 30, 0, DateTimeKind.Utc),
			To = new DateTime(2026, 1, 2, 15, 30, 0, DateTimeKind.Utc),
			IsSubscribe = true,
		};

		var candles = new List<CandleMessage>();

		await foreach (var candle in adapter
			.ConnectAndDownloadAsync<CandleMessage>(subscription)
			.WithCancellation(CancellationToken))
		{
			candles.Add(candle);
		}

		candles.Count.AssertEqual(OriginalTransactionIdAdapter.CandleCount,
			"data tagged with the original transaction id was discarded by the subscription filter");
	}

	#region SubscribeAsync Bug Tests

	/// <summary>
	/// Test that SubscribeAsync (non-generic) does not hang when cancellation token is cancelled
	/// and adapter does not send SubscriptionFinishedMessage.
	///
	/// BUG: Currently the method hangs because it awaits finishedTcs.Task after cancellation,
	/// but not all adapters send SubscriptionFinishedMessage on unsubscribe.
	/// </summary>
	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task SubscribeAsync_LiveSubscription_Cancel_ShouldNotHang()
	{
		// Arrange: adapter that does NOT send SubscriptionFinishedMessage on unsubscribe
		var adapter = new NoFinishedMessageAdapter();

		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Level1,
			SecurityId = new SecurityId { SecurityCode = "TEST", BoardCode = BoardCodes.Test },
			IsSubscribe = true,
			To = null, // live subscription
		};

		using var subCts = new CancellationTokenSource();

		// Act: start subscription
		var subscribeTask = adapter.SubscribeAsync(subscription, subCts.Token).AsTask();

		// Wait for subscription to be established
		await adapter.WaitForSubscriptionStarted(CancellationToken);

		// Cancel the subscription
		subCts.Cancel();

		// Assert: method should complete within 2 seconds, not hang
		var (cts, token) = CancellationToken.CreateChildToken(TimeSpan.FromSeconds(2));
		using (cts)
		{
			var completedTask = await Task.WhenAny(subscribeTask, Task.Delay(Timeout.Infinite, token));

			// If this fails, the method is hanging (bug exists)
			(completedTask == subscribeTask).AssertTrue(
				"SubscribeAsync should not hang when cancelled, even if adapter doesn't send SubscriptionFinishedMessage");
		}
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task SubscribeAsync_CancelBeforeInitialResponse_CompletesPromptly()
	{
		var adapter = new ControlledTestAdapter { AutoSendSubscriptionResponse = false };
		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Level1,
			SecurityId = new SecurityId { SecurityCode = "TEST", BoardCode = BoardCodes.Test },
			IsSubscribe = true,
			To = null,
		};

		using var subCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
		var subscribeTask = adapter.SubscribeAsync(subscription, subCts.Token).AsTask();

		await adapter.WaitForSubscriptionStarted(CancellationToken);
		adapter.OutMessageHandlerCount.AssertEqual(1, "SubscribeAsync must attach one response handler while waiting for the initial response");

		subCts.Cancel();
		(await adapter.WaitForUnsubscription(CancellationToken)).AssertEqual(subscription.TransactionId);

		var completedTask = await Task.WhenAny(subscribeTask, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken));
		var completedPromptly = completedTask == subscribeTask;

		// Keep a failing regression test self-cleaning: the old implementation waits forever for
		// the initial response even after cancellation, so release that wait before asserting.
		if (!completedPromptly)
			await adapter.SendSubscriptionResponse(subscription.TransactionId, CancellationToken.None);

		try
		{
			await subscribeTask;
		}
		catch (OperationCanceledException) when (subCts.IsCancellationRequested) { }

		adapter.OutMessageHandlerCount.AssertEqual(0, "SubscribeAsync must detach its response handler after cancellation");
		completedPromptly.AssertTrue("SubscribeAsync should complete promptly when cancelled before the initial response");
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task SubscribeAsync_CancelWhileSubscribeSendPending_UnsubscribesInOrder()
	{
		var adapter = new ControlledTestAdapter { HoldSubscriptionSend = true };
		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Level1,
			SecurityId = new SecurityId { SecurityCode = "TEST", BoardCode = BoardCodes.Test },
			IsSubscribe = true,
			To = null,
		};

		using var subCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
		var subscribeTask = adapter.SubscribeAsync(subscription, subCts.Token).AsTask();

		await adapter.WaitForSubscriptionStarted(CancellationToken);
		subCts.Cancel();

		var completedTask = await Task.WhenAny(subscribeTask, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken));
		var completedPromptly = completedTask == subscribeTask;
		var handlerDetachedPromptly = completedPromptly && adapter.OutMessageHandlerCount == 0;
		var unsubscribeOvertookSubscribe = adapter.HasReceivedUnsubscription;

		// Always release the transport operation before asserting so a failing implementation
		// cannot leave a pending send or its event handler in the shared test host.
		adapter.ReleaseSubscriptionSend();

		try
		{
			await subscribeTask;
		}
		catch (OperationCanceledException) when (subCts.IsCancellationRequested) { }

		(await adapter.WaitForUnsubscription(CancellationToken)).AssertEqual(subscription.TransactionId);

		completedPromptly.AssertTrue("SubscribeAsync should complete promptly while the adapter's subscribe send is still pending");
		handlerDetachedPromptly.AssertTrue("SubscribeAsync must detach its response handler before returning from cancellation");
		unsubscribeOvertookSubscribe.AssertFalse("Unsubscribe must not overtake the pending subscribe send");
		adapter.UnsubscriptionCount.AssertEqual(1, "Cancellation should send exactly one ordered unsubscribe");
		adapter.UnsubscribeTokenCanBeCanceled.AssertFalse("The cleanup timeout must not cancel the actual unsubscribe transport operation");
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task SubscribeAsync_Historical_CancelWhileWaitingForFinished_CompletesPromptly()
	{
		var adapter = new ControlledTestAdapter();
		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Level1,
			SecurityId = new SecurityId { SecurityCode = "TEST", BoardCode = BoardCodes.Test },
			IsSubscribe = true,
			From = DateTime.UtcNow.AddDays(-1),
			To = DateTime.UtcNow,
		};

		using var subCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
		var subscribeTask = adapter.SubscribeAsync(subscription, subCts.Token).AsTask();

		await adapter.WaitForSubscriptionStarted(CancellationToken);
		adapter.OutMessageHandlerCount.AssertEqual(1, "SubscribeAsync must keep one response handler while awaiting historical completion");

		subCts.Cancel();
		(await adapter.WaitForUnsubscription(CancellationToken)).AssertEqual(subscription.TransactionId);

		var completedTask = await Task.WhenAny(subscribeTask, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken));
		var completedPromptly = completedTask == subscribeTask;

		// Release the historical wait in the buggy implementation so the test does not leak the
		// subscription task or its event handler when the prompt-completion assertion fails.
		if (!completedPromptly)
			await adapter.SendSubscriptionFinished(subscription.TransactionId, CancellationToken.None);

		try
		{
			await subscribeTask;
		}
		catch (OperationCanceledException) when (subCts.IsCancellationRequested) { }

		adapter.OutMessageHandlerCount.AssertEqual(0, "SubscribeAsync must detach its response handler after historical cancellation");
		completedPromptly.AssertTrue("Historical SubscribeAsync should complete promptly when cancelled while awaiting finish");
	}

	/// <summary>
	/// Test that SubscribeAsync (non-generic) completes normally for historical subscription
	/// when SubscriptionFinishedMessage is received.
	/// </summary>
	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task SubscribeAsync_HistoricalSubscription_CompletesOnFinished()
	{
		var adapter = new ControlledTestAdapter();

		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Level1,
			SecurityId = new SecurityId { SecurityCode = "TEST", BoardCode = BoardCodes.Test },
			IsSubscribe = true,
			From = DateTime.UtcNow.AddDays(-1),
			To = DateTime.UtcNow, // historical subscription
		};

		// Act: start subscription
		var subscribeTask = adapter.SubscribeAsync(subscription, CancellationToken).AsTask();

		// Wait for subscription to be established
		await adapter.WaitForSubscriptionStarted(CancellationToken);

		// Send finished message
		await adapter.SendSubscriptionFinished(subscription.TransactionId, CancellationToken);

		// Assert: should complete within 2 seconds
		var (cts, token) = CancellationToken.CreateChildToken(TimeSpan.FromSeconds(2));
		using (cts)
		{
			var completedTask = await Task.WhenAny(subscribeTask, Task.Delay(Timeout.Infinite, token));
			(completedTask == subscribeTask).AssertTrue("SubscribeAsync should complete when SubscriptionFinishedMessage is received");
		}
	}

	/// <summary>
	/// Test that SubscribeAsync (non-generic) throws on subscription error.
	/// </summary>
	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task SubscribeAsync_SubscriptionError_Throws()
	{
		var adapter = new ControlledTestAdapter { AutoSendSubscriptionResponse = false };

		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Level1,
			SecurityId = new SecurityId { SecurityCode = "TEST", BoardCode = BoardCodes.Test },
			IsSubscribe = true,
			To = null,
		};

		// Act: start subscription
		var subscribeTask = adapter.SubscribeAsync(subscription, CancellationToken).AsTask();

		// Wait for subscription message to be received by adapter
		await adapter.WaitForSubscriptionStarted(CancellationToken);

		// Send error response (instead of success)
		await adapter.SendSubscriptionError(subscription.TransactionId, new InvalidOperationException("Test error"), CancellationToken);

		// Assert: should throw
		await ThrowsExactlyAsync<InvalidOperationException>(async () => await subscribeTask);
	}

	/// <summary>
	/// The caller can dispose the transport as soon as the enumerator returns. A pending
	/// unsubscribe must have a chance to finish first, even if the peer has just disconnected.
	/// </summary>
	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task SubscribeAsyncGeneric_Cancel_WaitsForTheUnsubscribeWrite()
	{
		var write = AsyncHelper.CreateTaskCompletionSource<bool>();
		using var adapter = new ControlledTestAdapter { UnsubscribeWrite = write.Task };
		using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
		var sub = new MarketDataMessage
		{
			DataType2 = DataType.Level1,
			SecurityId = new SecurityId { SecurityCode = "TEST", BoardCode = BoardCodes.Test },
		};

		var stream = adapter.SubscribeAsync<Level1ChangeMessage>(sub).GetAsyncEnumerator(cts.Token);
		var first = stream.MoveNextAsync();
		await adapter.WaitForSubscriptionStarted(CancellationToken);
		await adapter.SendLevel1Data(sub.TransactionId, CancellationToken);
		IsTrue(await first);
		await cts.CancelAsync();

		var cleanup = stream.DisposeAsync().AsTask();
		AreEqual(sub.TransactionId, await adapter.WaitForUnsubscription(CancellationToken));
		var returnedEarly = cleanup.IsCompleted;
		write.SetException(new ObjectDisposedException("NetworkStream"));
		await cleanup;
		IsFalse(returnedEarly, "The caller could close the stream before the unsubscribe write completed.");
		AreEqual(1, adapter.UnsubscriptionCount);
		IsFalse(adapter.UnsubscribeTokenCanBeCanceled);
	}

	[TestMethod]
	[Timeout(8000, CooperativeCancellation = true)]
	public async Task DisposingAfterCancellationDoesNotCloseTheTransportDuringASlowUnsubscribe()
	{
		var write = AsyncHelper.CreateTaskCompletionSource<bool>();
		using var adapter = new ControlledTestAdapter { UnsubscribeWrite = write.Task };
		using var stop = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
		var request = new MarketDataMessage
		{
			DataType2 = DataType.Level1,
			SecurityId = new SecurityId { SecurityCode = "TEST", BoardCode = BoardCodes.Test },
		};
		var stream = adapter.SubscribeAsync<Level1ChangeMessage>(request).GetAsyncEnumerator(stop.Token);
		var first = stream.MoveNextAsync();
		await adapter.WaitForSubscriptionStarted(CancellationToken);
		await adapter.SendLevel1Data(request.TransactionId, CancellationToken);
		IsTrue(await first);
		await stop.CancelAsync();

		var cleanup = stream.DisposeAsync().AsTask();
		try
		{
			AreEqual(request.TransactionId, await adapter.WaitForUnsubscription(CancellationToken));
			// Keep the write in flight past the one-second response deadline. There is no
			// response to wait for until the transport can finish sending the request.
			await Task.WhenAny(cleanup, Task.Delay(TimeSpan.FromSeconds(2), CancellationToken));
			if (cleanup.IsCompleted)
			{
				await cleanup;
				adapter.Dispose();
			}

			IsFalse(adapter.IsDisposed && !write.Task.IsCompleted,
				"The caller regained ownership and closed the transport while the unsubscribe was still writing.");
		}
		finally
		{
			write.TrySetException(new ObjectDisposedException("NetworkStream"));
			await cleanup;
		}
	}

	/// <summary>
	/// Test that generic SubscribeAsync completes on cancellation without hanging.
	/// </summary>
	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task SubscribeAsyncGeneric_Cancel_CompletesWithoutHang()
	{
		var adapter = new NoFinishedMessageAdapter();

		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Level1,
			SecurityId = new SecurityId { SecurityCode = "TEST", BoardCode = BoardCodes.Test },
			IsSubscribe = true,
			To = null,
		};

		using var cts = new CancellationTokenSource();

		// Act: start enumeration
		var items = new List<Level1ChangeMessage>();
		var enumerateTask = Task.Run(async () =>
		{
			await foreach (var item in adapter.SubscribeAsync<Level1ChangeMessage>(subscription).WithCancellation(cts.Token))
			{
				items.Add(item);
			}
		}, CancellationToken);

		await adapter.WaitForSubscriptionStarted(CancellationToken);

		// Send some data
		await adapter.SendLevel1Data(subscription.TransactionId, CancellationToken);

		await Helper.WaitUntilAsync(() => items.Count > 0, CancellationToken);

		// Cancel
		cts.Cancel();

		// Assert: enumeration should complete within 2 seconds
		var (childCts, childToken) = CancellationToken.CreateChildToken(TimeSpan.FromSeconds(2));
		using (childCts)
		{
			var completedTask = await Task.WhenAny(enumerateTask, Task.Delay(Timeout.Infinite, childToken));
			(completedTask == enumerateTask).AssertTrue("SubscribeAsync<T> should complete on cancellation");
		}

		// Sent exactly 1 data message, should receive exactly 1
		HasCount(1, items);
	}

	/// <summary>
	/// Test that generic SubscribeAsync yields messages correctly.
	/// </summary>
	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task SubscribeAsyncGeneric_YieldsMessages()
	{
		var adapter = new ControlledTestAdapter();

		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Level1,
			SecurityId = new SecurityId { SecurityCode = "TEST", BoardCode = BoardCodes.Test },
			IsSubscribe = true,
			From = DateTime.UtcNow.AddDays(-1),
			To = DateTime.UtcNow,
		};

		var items = new List<Level1ChangeMessage>();

		// Act
		var enumerateTask = Task.Run(async () =>
		{
			await foreach (var item in adapter.SubscribeAsync<Level1ChangeMessage>(subscription).WithCancellation(CancellationToken))
			{
				items.Add(item);
			}
		}, CancellationToken);

		await adapter.WaitForSubscriptionStarted(CancellationToken);

		// Send data
		for (int i = 0; i < 5; i++)
		{
			await adapter.SendLevel1Data(subscription.TransactionId, CancellationToken, 100 + i);
		}

		// Finish
		await adapter.SendSubscriptionFinished(subscription.TransactionId, CancellationToken);

		await enumerateTask.WithCancellation(CancellationToken);

		// Assert
		items.Count.AssertEqual(5);
		items.Select(m => m.TryGetDecimal(Level1Fields.LastTradePrice))
			.SequenceEqual(Enumerable.Range(100, 5).Select(price => (decimal?)price))
			.AssertTrue("Generic subscription should preserve Level1 prices and order");
	}

	#endregion

	#region Bug Test Helper Adapters

	/// <summary>
	/// Adapter that does NOT send SubscriptionFinishedMessage on unsubscribe.
	/// This simulates real-world adapters that don't always send finish messages.
	/// </summary>
	private class NoFinishedMessageAdapter : MessageAdapter
	{
		private readonly TaskCompletionSource<bool> _subscriptionStarted = AsyncHelper.CreateTaskCompletionSource<bool>();

		public NoFinishedMessageAdapter() : base(new IncrementalIdGenerator()) { }

		public Task WaitForSubscriptionStarted(CancellationToken cancellationToken)
			=> _subscriptionStarted.Task.WithCancellation(cancellationToken);

		public async ValueTask SendLevel1Data(long subscriptionId, CancellationToken cancellationToken, decimal price = 100m)
		{
			var msg = new Level1ChangeMessage
			{
				SecurityId = new SecurityId { SecurityCode = "TEST", BoardCode = BoardCodes.Test },
				ServerTime = DateTime.UtcNow,
				SubscriptionId = subscriptionId,
			}.TryAdd(Level1Fields.LastTradePrice, price);

			await SendOutMessageAsync(msg, cancellationToken);
		}

		public override async ValueTask SendInMessageAsync(Message message, CancellationToken cancellationToken)
		{
			switch (message)
			{
				case MarketDataMessage mdm when mdm.IsSubscribe:
					// Send response (subscription started)
					await SendOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = mdm.TransactionId }, cancellationToken);
					_subscriptionStarted.TrySetResult(true);
					break;

				case MarketDataMessage mdm when !mdm.IsSubscribe:
					// Unsubscribe - intentionally do NOT send SubscriptionFinishedMessage
					// This is the bug scenario - adapter doesn't confirm unsubscribe
					break;
			}
		}
	}

	/// <summary>
	/// Adapter that allows controlled sending of responses.
	/// </summary>
	private class ControlledTestAdapter : MessageAdapter
	{
		private readonly TaskCompletionSource<bool> _subscriptionStarted = AsyncHelper.CreateTaskCompletionSource<bool>();
		private readonly TaskCompletionSource<bool> _releaseSubscriptionSend = AsyncHelper.CreateTaskCompletionSource<bool>();
		private readonly TaskCompletionSource<long> _unsubscriptionReceived = AsyncHelper.CreateTaskCompletionSource<long>();
		private int _unsubscriptionCount;
		private static readonly System.Reflection.FieldInfo _outMessageHandlersField = typeof(MessageAdapter)
			.GetField("_newOutMessageAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
			?? throw new InvalidOperationException("MessageAdapter outgoing handler field was not found.");

		public ControlledTestAdapter() : base(new IncrementalIdGenerator()) { }

		/// <summary>
		/// If true, automatically sends success response when subscribe message is received.
		/// Set to false to manually control responses (e.g., for error testing).
		/// </summary>
		public bool AutoSendSubscriptionResponse { get; set; } = true;
		public bool HoldSubscriptionSend { get; set; }
		public Task UnsubscribeWrite { get; init; } = Task.CompletedTask;
		public bool HasReceivedUnsubscription => _unsubscriptionReceived.Task.IsCompleted;
		public int UnsubscriptionCount => Volatile.Read(ref _unsubscriptionCount);
		public bool UnsubscribeTokenCanBeCanceled { get; private set; }
		public int OutMessageHandlerCount => (_outMessageHandlersField.GetValue(this) as Delegate)?.GetInvocationList().Length ?? 0;

		public Task WaitForSubscriptionStarted(CancellationToken cancellationToken)
			=> _subscriptionStarted.Task.WithCancellation(cancellationToken);

		public Task<long> WaitForUnsubscription(CancellationToken cancellationToken)
			=> _unsubscriptionReceived.Task.WithCancellation(cancellationToken);

		public void ReleaseSubscriptionSend()
			=> _releaseSubscriptionSend.TrySetResult(true);

		public async ValueTask SendSubscriptionResponse(long subscriptionId, CancellationToken cancellationToken)
		{
			await SendOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = subscriptionId }, cancellationToken);
		}

		public async ValueTask SendSubscriptionFinished(long subscriptionId, CancellationToken cancellationToken)
		{
			await SendOutMessageAsync(new SubscriptionFinishedMessage { OriginalTransactionId = subscriptionId }, cancellationToken);
		}

		public async ValueTask SendSubscriptionError(long subscriptionId, Exception error, CancellationToken cancellationToken)
		{
			await SendOutMessageAsync(new SubscriptionResponseMessage
			{
				OriginalTransactionId = subscriptionId,
				Error = error,
			}, cancellationToken);
		}

		public async ValueTask SendLevel1Data(long subscriptionId, CancellationToken cancellationToken, decimal price = 100m)
		{
			var msg = new Level1ChangeMessage
			{
				SecurityId = new SecurityId { SecurityCode = "TEST", BoardCode = BoardCodes.Test },
				ServerTime = DateTime.UtcNow,
				SubscriptionId = subscriptionId,
			}.TryAdd(Level1Fields.LastTradePrice, price);

			await SendOutMessageAsync(msg, cancellationToken);
		}

		public override async ValueTask SendInMessageAsync(Message message, CancellationToken cancellationToken)
		{
			switch (message)
			{
				case MarketDataMessage mdm when mdm.IsSubscribe:
					_subscriptionStarted.TrySetResult(true);

					if (HoldSubscriptionSend)
						await _releaseSubscriptionSend.Task.NoWait();

					if (AutoSendSubscriptionResponse)
						await SendOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = mdm.TransactionId }, cancellationToken);
					break;

				case MarketDataMessage mdm when !mdm.IsSubscribe:
					UnsubscribeTokenCanBeCanceled = cancellationToken.CanBeCanceled;
					Interlocked.Increment(ref _unsubscriptionCount);
					_unsubscriptionReceived.TrySetResult(mdm.OriginalTransactionId);
					await UnsubscribeWrite;
					// Unsubscribe - send response (not finished - finished is for subscription completion)
					await SendOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = mdm.TransactionId }, cancellationToken);
					break;
			}
		}
	}

	#endregion

	#region RegisterOrderAndWaitAsync Tests

	/// <summary>
	/// Adapter for order lifecycle tests.
	/// </summary>
	private class OrderTestAdapter : MessageAdapter
	{
		private readonly TaskCompletionSource<bool> _orderReceived = AsyncHelper.CreateTaskCompletionSource<bool>();
		private OrderRegisterMessage _lastOrder;
		private OrderCancelMessage _lastCancel;

		public OrderTestAdapter() : base(new IncrementalIdGenerator()) { }

		public OrderRegisterMessage LastOrder => _lastOrder;
		public OrderCancelMessage LastCancel => _lastCancel;

		public Task WaitForOrderReceived(CancellationToken cancellationToken)
			=> _orderReceived.Task.WithCancellation(cancellationToken);

		public async ValueTask SendOrderExecution(long origTransId, CancellationToken cancellationToken, OrderStates? state = null, long? orderId = null,
			decimal? tradePrice = null, decimal? tradeVolume = null, Exception error = null)
		{
			await SendOutMessageAsync(new ExecutionMessage
			{
				DataTypeEx = DataType.Transactions,
				OriginalTransactionId = origTransId,
				OrderId = orderId,
				OrderState = state,
				TradePrice = tradePrice,
				TradeVolume = tradeVolume,
				Error = error,
				HasOrderInfo = state != null || orderId != null,
				ServerTime = DateTime.UtcNow,
			}, cancellationToken);
		}

		public override ValueTask SendInMessageAsync(Message message, CancellationToken cancellationToken)
		{
			switch (message)
			{
				case OrderRegisterMessage reg:
					_lastOrder = reg;
					_orderReceived.TrySetResult(true);
					break;

				case OrderCancelMessage cancel:
					_lastCancel = cancel;
					break;
			}

			return default;
		}
	}

	[TestMethod]
	public void RegisterOrderAsync_NullAdapter_Throws()
	{
		IMessageAdapter adapter = null;
		var order = new OrderRegisterMessage();

		ThrowsExactly<ArgumentNullException>(() => adapter.RegisterOrderAndWaitAsync(order));
	}

	[TestMethod]
	public void RegisterOrderAsync_NullOrder_Throws()
	{
		var adapter = new OrderTestAdapter();

		ThrowsExactly<ArgumentNullException>(() => adapter.RegisterOrderAndWaitAsync(null));
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task RegisterOrderAsync_OrderAccepted_ReturnsExecutions()
	{
		var adapter = new OrderTestAdapter();

		var order = new OrderRegisterMessage
		{
			SecurityId = new SecurityId { SecurityCode = "AAPL", BoardCode = BoardCodes.Test },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		var executions = new List<ExecutionMessage>();

		var enumTask = Task.Run(async () =>
		{
			await foreach (var exec in adapter.RegisterOrderAndWaitAsync(order).WithCancellation(CancellationToken))
				executions.Add(exec);
		}, CancellationToken);

		await adapter.WaitForOrderReceived(CancellationToken);

		var transId = order.TransactionId;
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Active, orderId: 123);
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Done, orderId: 123);

		await enumTask.WithCancellation(CancellationToken);

		HasCount(2, executions);
		AreEqual(OrderStates.Active, executions[0].OrderState);
		AreEqual(123L, executions[0].OrderId);
		AreEqual(OrderStates.Done, executions[1].OrderState);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task RegisterOrderAsync_WithTrades_ReturnsAllExecutions()
	{
		var adapter = new OrderTestAdapter();

		var order = new OrderRegisterMessage
		{
			SecurityId = new SecurityId { SecurityCode = "AAPL", BoardCode = BoardCodes.Test },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		var executions = new List<ExecutionMessage>();

		var enumTask = Task.Run(async () =>
		{
			await foreach (var exec in adapter.RegisterOrderAndWaitAsync(order).WithCancellation(CancellationToken))
				executions.Add(exec);
		}, CancellationToken);

		await adapter.WaitForOrderReceived(CancellationToken);

		var transId = order.TransactionId;
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Active, orderId: 123);
		await adapter.SendOrderExecution(transId, CancellationToken, orderId: 123, tradePrice: 100.5m, tradeVolume: 5);
		await adapter.SendOrderExecution(transId, CancellationToken, orderId: 123, tradePrice: 100.6m, tradeVolume: 5);
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Done, orderId: 123);

		await enumTask.WithCancellation(CancellationToken);

		HasCount(4, executions);
		AreEqual(100.5m, executions[1].TradePrice);
		AreEqual(5m, executions[1].TradeVolume);
		AreEqual(100.6m, executions[2].TradePrice);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task RegisterOrderAsync_CancellationSendsCancelMessage()
	{
		var adapter = new OrderTestAdapter();

		var order = new OrderRegisterMessage
		{
			SecurityId = new SecurityId { SecurityCode = "AAPL", BoardCode = BoardCodes.Test },
			PortfolioName = "TestPortfolio",
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		using var cts = new CancellationTokenSource();

		var executions = new List<ExecutionMessage>();

		var enumTask = Task.Run(async () =>
		{
			await foreach (var exec in adapter.RegisterOrderAndWaitAsync(order).WithCancellation(cts.Token))
			{
				executions.Add(exec);
				if (exec.OrderState == OrderStates.Active)
					cts.Cancel();
			}
		}, CancellationToken);

		await adapter.WaitForOrderReceived(CancellationToken);

		var transId = order.TransactionId;
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Active, orderId: 456);

		// Wait for cancel to be sent
		await Helper.WaitUntilAsync(() => adapter.LastCancel != null, CancellationToken);

		// Send done after cancel
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Done, orderId: 456);

		await enumTask.WithCancellation(CancellationToken);

		adapter.LastCancel.AssertNotNull();
		AreEqual(456L, adapter.LastCancel.OrderId);
		AreEqual("AAPL", adapter.LastCancel.SecurityId.SecurityCode);
		AreEqual("TestPortfolio", adapter.LastCancel.PortfolioName);
		AreEqual(Sides.Buy, adapter.LastCancel.Side);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task RegisterOrderAsync_AssignsTransactionIdIfZero()
	{
		var adapter = new OrderTestAdapter();

		var order = new OrderRegisterMessage
		{
			TransactionId = 0,
			SecurityId = new SecurityId { SecurityCode = "AAPL", BoardCode = BoardCodes.Test },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		var enumTask = Task.Run(async () =>
		{
			await foreach (var _ in adapter.RegisterOrderAndWaitAsync(order).WithCancellation(CancellationToken))
			{ }
		}, CancellationToken);

		await adapter.WaitForOrderReceived(CancellationToken);

		AreNotEqual(0L, order.TransactionId);

		await adapter.SendOrderExecution(order.TransactionId, CancellationToken, OrderStates.Done, orderId: 123);

		await enumTask.WithCancellation(CancellationToken);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task RegisterOrderAsync_CancelledToken_YieldsNothing()
	{
		var adapter = new OrderTestAdapter();

		var order = new OrderRegisterMessage
		{
			SecurityId = new SecurityId { SecurityCode = "AAPL", BoardCode = BoardCodes.Test },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		using var cts = new CancellationTokenSource();
		cts.Cancel();

		var count = 0;
		await foreach (var _ in adapter.RegisterOrderAndWaitAsync(order).WithCancellation(cts.Token))
			count++;

		AreEqual(0, count);
		adapter.LastOrder.AssertNull("Cancelled registration must not be sent to the adapter");
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task RegisterOrderAsync_OrderFailed_CompletesWithError()
	{
		var adapter = new OrderTestAdapter();

		var order = new OrderRegisterMessage
		{
			SecurityId = new SecurityId { SecurityCode = "AAPL", BoardCode = BoardCodes.Test },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		var executions = new List<ExecutionMessage>();
		Exception caughtError = null;

		var enumTask = Task.Run(async () =>
		{
			try
			{
				await foreach (var exec in adapter.RegisterOrderAndWaitAsync(order).WithCancellation(CancellationToken))
					executions.Add(exec);
			}
			catch (InvalidOperationException ex)
			{
				caughtError = ex;
			}
		}, CancellationToken);

		await adapter.WaitForOrderReceived(CancellationToken);

		await adapter.SendOrderExecution(order.TransactionId, CancellationToken, OrderStates.Failed, error: new InvalidOperationException("Order rejected"));

		await enumTask.WithCancellation(CancellationToken);

		HasCount(1, executions);
		AreEqual(OrderStates.Failed, executions[0].OrderState);
		caughtError.AssertNotNull();
		AreEqual("Order rejected", caughtError.Message);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task RegisterOrderAsync_FiltersOtherTransactions()
	{
		var adapter = new OrderTestAdapter();

		var order = new OrderRegisterMessage
		{
			SecurityId = new SecurityId { SecurityCode = "AAPL", BoardCode = BoardCodes.Test },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		var executions = new List<ExecutionMessage>();

		var enumTask = Task.Run(async () =>
		{
			await foreach (var exec in adapter.RegisterOrderAndWaitAsync(order).WithCancellation(CancellationToken))
				executions.Add(exec);
		}, CancellationToken);

		await adapter.WaitForOrderReceived(CancellationToken);

		var transId = order.TransactionId;
		var otherTransId1 = transId + 100;
		var otherTransId2 = transId + 200;

		// Send updates for OTHER transactions - should be filtered out
		await adapter.SendOrderExecution(otherTransId1, CancellationToken, OrderStates.Active, orderId: 999);
		await adapter.SendOrderExecution(otherTransId2, CancellationToken, OrderStates.Active, orderId: 888);

		// Send updates for OUR transaction
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Active, orderId: 123);

		// More updates for other transactions
		await adapter.SendOrderExecution(otherTransId1, CancellationToken, orderId: 999, tradePrice: 50m, tradeVolume: 5);
		await adapter.SendOrderExecution(otherTransId2, CancellationToken, OrderStates.Done, orderId: 888);

		// Trade for our order
		await adapter.SendOrderExecution(transId, CancellationToken, orderId: 123, tradePrice: 100.5m, tradeVolume: 5);

		// More noise
		await adapter.SendOrderExecution(otherTransId1, CancellationToken, OrderStates.Done, orderId: 999);

		// Complete our order
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Done, orderId: 123);

		await enumTask.WithCancellation(CancellationToken);

		// Should only have 3 executions for our order: Active, Trade, Done
		HasCount(3, executions);
		AreEqual(OrderStates.Active, executions[0].OrderState);
		AreEqual(123L, executions[0].OrderId);
		AreEqual(100.5m, executions[1].TradePrice);
		AreEqual(5m, executions[1].TradeVolume);
		AreEqual(OrderStates.Done, executions[2].OrderState);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task RegisterOrderAsync_MatchesByOrderIdAfterAssignment()
	{
		var adapter = new OrderTestAdapter();

		var order = new OrderRegisterMessage
		{
			SecurityId = new SecurityId { SecurityCode = "AAPL", BoardCode = BoardCodes.Test },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		var executions = new List<ExecutionMessage>();

		var enumTask = Task.Run(async () =>
		{
			await foreach (var exec in adapter.RegisterOrderAndWaitAsync(order).WithCancellation(CancellationToken))
				executions.Add(exec);
		}, CancellationToken);

		await adapter.WaitForOrderReceived(CancellationToken);

		var transId = order.TransactionId;

		// First message assigns OrderId
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Active, orderId: 555);

		// Subsequent messages come with OrderId but different OriginalTransactionId (some exchanges do this)
		// Should still match because we track OrderId after it's assigned
		var exec2 = new ExecutionMessage
		{
			DataTypeEx = DataType.Transactions,
			OriginalTransactionId = 0, // No transaction ID
			OrderId = 555,             // But has our OrderId
			TradePrice = 100.5m,
			TradeVolume = 3,
			HasOrderInfo = true,
			ServerTime = DateTime.UtcNow,
		};
		await adapter.SendOutMessageAsync(exec2, CancellationToken);

		// Complete
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Done, orderId: 555);

		await enumTask.WithCancellation(CancellationToken);

		// Should have all 3: Active, Trade (matched by OrderId), Done
		HasCount(3, executions);
		AreEqual(OrderStates.Active, executions[0].OrderState);
		AreEqual(100.5m, executions[1].TradePrice);
		AreEqual(OrderStates.Done, executions[2].OrderState);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task RegisterOrderAsync_FullLifecycle_AllStatesAndTrades()
	{
		var adapter = new OrderTestAdapter();

		var order = new OrderRegisterMessage
		{
			SecurityId = new SecurityId { SecurityCode = "SBER", BoardCode = "TQBR" },
			PortfolioName = "TestPortfolio",
			Price = 250,
			Volume = 100,
			Side = Sides.Buy,
		};

		var executions = new List<ExecutionMessage>();

		var enumTask = Task.Run(async () =>
		{
			await foreach (var exec in adapter.RegisterOrderAndWaitAsync(order).WithCancellation(CancellationToken))
				executions.Add(exec);
		}, CancellationToken);

		await adapter.WaitForOrderReceived(CancellationToken);

		var transId = order.TransactionId;

		// 1. Order pending (some exchanges send this)
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Pending);

		// 2. Order accepted and active
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Active, orderId: 12345);

		// 3. First partial fill - 30 units
		await adapter.SendOrderExecution(transId, CancellationToken, orderId: 12345, tradePrice: 249.5m, tradeVolume: 30);

		// 4. Second partial fill - 50 units
		await adapter.SendOrderExecution(transId, CancellationToken, orderId: 12345, tradePrice: 249.8m, tradeVolume: 50);

		// 5. Final fill - 20 units, order complete
		await adapter.SendOrderExecution(transId, CancellationToken, orderId: 12345, tradePrice: 250.0m, tradeVolume: 20);
		await adapter.SendOrderExecution(transId, CancellationToken, OrderStates.Done, orderId: 12345);

		await enumTask.WithCancellation(CancellationToken);

		// Verify all states and trades received
		HasCount(6, executions);

		// State progression
		AreEqual(OrderStates.Pending, executions[0].OrderState);
		AreEqual(OrderStates.Active, executions[1].OrderState);
		AreEqual(12345L, executions[1].OrderId);

		// Trades
		AreEqual(249.5m, executions[2].TradePrice);
		AreEqual(30m, executions[2].TradeVolume);

		AreEqual(249.8m, executions[3].TradePrice);
		AreEqual(50m, executions[3].TradeVolume);

		AreEqual(250.0m, executions[4].TradePrice);
		AreEqual(20m, executions[4].TradeVolume);

		// Final state
		AreEqual(OrderStates.Done, executions[5].OrderState);
	}

	#endregion

	#region IConnector.RegisterOrderAndWaitAsync Tests

	[TestMethod]
	public void Connector_RegisterOrderAsync_NullConnector_Throws()
	{
		IConnector connector = null;
		var order = new Order();

		ThrowsExactly<ArgumentNullException>(() => connector.RegisterOrderAndWaitAsync(order));
	}

	[TestMethod]
	public void Connector_RegisterOrderAsync_NullOrder_Throws()
	{
		using var connector = new TestConnector();

		ThrowsExactly<ArgumentNullException>(() => connector.RegisterOrderAndWaitAsync(null));
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Connector_RegisterOrderAsync_CancelledToken_YieldsNothing()
	{
		using var connector = new TestConnector();
		var adapter = new MockAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		var order = new Order
		{
			Security = new Security { Id = "AAPL@TEST" },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		using var cts = new CancellationTokenSource();
		cts.Cancel();

		var count = 0;
		await foreach (var _ in connector.RegisterOrderAndWaitAsync(order).WithCancellation(cts.Token))
			count++;

		AreEqual(0, count);
		AreEqual(0L, adapter.LastOrderTransactionId, "Cancelled registration must not reach the connector adapter");
		adapter.SentMessages.OfType<OrderRegisterMessage>().Any()
			.AssertFalse("No OrderRegisterMessage should be sent for an already-cancelled token");
	}

	[TestMethod]
	[Timeout(30000, CooperativeCancellation = true)]
	public async Task Connector_RegisterOrderAsync_OrderAccepted_ReturnsEvents()
	{
		using var connector = new TestConnector();
		var adapter = new MockAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);

		var security = new Security { Id = "AAPL@TEST" };
		await connector.SendOutMessageAsync(security.ToMessage(), CancellationToken);

		var order = new Order
		{
			Security = security,
			Portfolio = new Portfolio { Name = "Test" },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		var events = new List<(Order order, MyTrade trade)>();

		// track all OrderReceived events
		var allOrderReceived = new List<Order>();
		var bothReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

		connector.OrderReceived += (_, o) =>
		{
			allOrderReceived.Add(o);

			if (allOrderReceived.Count >= 2)
				bothReceived.TrySetResult();
		};

		var enumTask = Task.Run(async () =>
		{
			await foreach (var evt in connector.RegisterOrderAndWaitAsync(order).WithCancellation(CancellationToken))
				events.Add(evt);
		}, CancellationToken);

		// Wait for order to reach Pending state (connector processed registration)
		await Helper.WaitUntilAsync(() => order.State != OrderStates.None, CancellationToken);

		var transId = order.TransactionId;

		// Simulate order accepted
		await adapter.SimulateOrderExecution(transId, CancellationToken, OrderStates.Active, orderId: 123);

		// Wait for state change via order object
		await Helper.WaitUntilAsync(() => order.State == OrderStates.Active, CancellationToken);

		// Waited for, not polled for: the order reaching Active is raised before the notification for
		// it has been delivered, and a poll bounded by a fixed number of milliseconds is a bet on how
		// loaded the machine is. The method's own timeout is what fails a notification that never comes.
		await bothReceived.Task.WithCancellation(CancellationToken);

		allOrderReceived.Count.AssertEqual(2, $"OrderReceived should have fired. Order state: {order.State}, Id: {order.Id}");

		// Simulate order filled
		await adapter.SimulateOrderExecution(transId, CancellationToken, OrderStates.Done, orderId: 123);

		await enumTask.WithCancellation(CancellationToken);

		// Connector fires OrderReceived for multiple state transitions (Pending, Active, Done)
		// Since Order is mutable, all events reference the same object with final state
		events.Count.AssertEqual(3, "Should receive events for Pending, Active and Done states");
		AreEqual(OrderStates.Done, order.State);
		AreEqual(123L, order.Id);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Connector_RegisterOrderAsync_WithTrades_ReturnsTradeEvents()
	{
		using var connector = new TestConnector();
		var adapter = new MockAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);

		var security = new Security { Id = "AAPL@TEST" };
		await connector.SendOutMessageAsync(security.ToMessage(), CancellationToken);

		var order = new Order
		{
			Security = security,
			Portfolio = new Portfolio { Name = "Test" },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		var events = new List<(Order order, MyTrade trade)>();

		var enumTask = Task.Run(async () =>
		{
			await foreach (var evt in connector.RegisterOrderAndWaitAsync(order).WithCancellation(CancellationToken))
				events.Add(evt);
		}, CancellationToken);

		await Helper.WaitUntilAsync(() => adapter.LastOrderTransactionId != 0, CancellationToken);

		var transId = adapter.LastOrderTransactionId;

		// Simulate order accepted
		await adapter.SimulateOrderExecution(transId, CancellationToken, OrderStates.Active, orderId: 123);
		// Simulate partial fill (trade)
		await adapter.SimulateOrderExecution(transId, CancellationToken, orderId: 123, tradePrice: 100.5m, tradeVolume: 5, tradeId: 1001);
		// Simulate second fill (trade)
		await adapter.SimulateOrderExecution(transId, CancellationToken, orderId: 123, tradePrice: 100.6m, tradeVolume: 5, tradeId: 1002);
		// Simulate order done
		await adapter.SimulateOrderExecution(transId, CancellationToken, OrderStates.Done, orderId: 123);

		await enumTask.WithCancellation(CancellationToken);

		// Connector fires OrderReceived for state transitions AND OwnTradeReceived for trades.
		// Trade fills with HasOrderInfo=true trigger both OrderReceived and OwnTradeReceived:
		// Pending(1) + Active(1) + Trade1(2: order+trade) + Trade2(2: order+trade) + Done(1) = 7
		events.Count.AssertEqual(7, "Should receive events for order states and trades");

		// Verify final order state
		AreEqual(OrderStates.Done, order.State);
		AreEqual(123L, order.Id);

		// Verify we received trade events
		var tradeEvents = events.Where(e => e.trade != null).ToList();
		tradeEvents.Count.AssertEqual(2, "Should have received trade events");

		// Verify trade prices are present in events
		var tradePrices = tradeEvents.Select(e => e.trade.Trade.Price).ToList();
		tradePrices.AssertContains(100.5m);
		tradePrices.AssertContains(100.6m);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Connector_RegisterOrderAsync_CancellationSendsCancelOrder()
	{
		using var connector = new TestConnector();
		var adapter = new MockAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);

		var security = new Security { Id = "AAPL@TEST" };
		await connector.SendOutMessageAsync(security.ToMessage(), CancellationToken);

		var order = new Order
		{
			Security = security,
			Portfolio = new Portfolio { Name = "Test" },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		using var cts = new CancellationTokenSource();

		var events = new List<(Order order, MyTrade trade)>();

		var enumTask = Task.Run(async () =>
		{
			await foreach (var evt in connector.RegisterOrderAndWaitAsync(order).WithCancellation(cts.Token))
			{
				events.Add(evt);
				if (evt.order.State == OrderStates.Active)
					cts.Cancel(); // Cancel after order becomes active
			}
		}, CancellationToken);

		await Helper.WaitUntilAsync(() => adapter.LastOrderTransactionId != 0, CancellationToken);

		var transId = adapter.LastOrderTransactionId;

		// Simulate order accepted
		await adapter.SimulateOrderExecution(transId, CancellationToken, OrderStates.Active, orderId: 456);

		// Wait for cancel message to be sent
		await Helper.WaitUntilAsync(() => adapter.LastCancelMessage != null, CancellationToken);

		// Simulate order cancelled
		await adapter.SimulateOrderExecution(transId, CancellationToken, OrderStates.Done, orderId: 456);

		await enumTask.WithCancellation(CancellationToken);

		adapter.LastCancelMessage.AssertNotNull();
		AreEqual(456L, adapter.LastCancelMessage.OrderId);
		AreEqual("AAPL", adapter.LastCancelMessage.SecurityId.SecurityCode);
		AreEqual("Test", adapter.LastCancelMessage.PortfolioName);
		AreEqual(Sides.Buy, adapter.LastCancelMessage.Side);
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Connector_RegisterOrderAsync_FiltersOtherOrders()
	{
		using var connector = new TestConnector();
		var adapter = new MockAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);

		var security = new Security { Id = "AAPL@TEST" };
		await connector.SendOutMessageAsync(security.ToMessage(), CancellationToken);

		var order = new Order
		{
			Security = security,
			Portfolio = new Portfolio { Name = "Test" },
			Price = 100,
			Volume = 10,
			Side = Sides.Buy,
		};

		var events = new List<(Order order, MyTrade trade)>();

		var enumTask = Task.Run(async () =>
		{
			await foreach (var evt in connector.RegisterOrderAndWaitAsync(order).WithCancellation(CancellationToken))
				events.Add(evt);
		}, CancellationToken);

		await Helper.WaitUntilAsync(() => adapter.LastOrderTransactionId != 0, CancellationToken);

		var transId = adapter.LastOrderTransactionId;
		var otherTransId1 = transId + 100;
		var otherTransId2 = transId + 200;

		// Send updates for OTHER orders - should be filtered out
		await adapter.SimulateOrderExecution(otherTransId1, CancellationToken, OrderStates.Active, orderId: 999);
		await adapter.SimulateOrderExecution(otherTransId2, CancellationToken, OrderStates.Active, orderId: 888);

		// Send update for OUR order
		await adapter.SimulateOrderExecution(transId, CancellationToken, OrderStates.Active, orderId: 123);

		// More updates for other orders
		await adapter.SimulateOrderExecution(otherTransId1, CancellationToken, orderId: 999, tradePrice: 50m, tradeVolume: 5, tradeId: 5001);
		await adapter.SimulateOrderExecution(otherTransId2, CancellationToken, OrderStates.Done, orderId: 888);

		// Trade for our order
		await adapter.SimulateOrderExecution(transId, CancellationToken, orderId: 123, tradePrice: 100.5m, tradeVolume: 5, tradeId: 2001);

		// More noise
		await adapter.SimulateOrderExecution(otherTransId1, CancellationToken, OrderStates.Done, orderId: 999);

		// Complete our order
		await adapter.SimulateOrderExecution(transId, CancellationToken, OrderStates.Done, orderId: 123);

		await enumTask.WithCancellation(CancellationToken);

		// Verify we received events for our order only
		// Pending(1) + Active(1) + Trade(2: order+trade) + Done(1) = 5
		events.Count.AssertEqual(5, "Should receive events for our order (Pending, Active, Trade, Done)");

		// Verify final order state - all events reference the same mutable Order
		AreEqual(OrderStates.Done, order.State);
		AreEqual(123L, order.Id);

		// Verify we received the trade for our order
		var tradeEvents = events.Where(e => e.trade != null).ToList();
		tradeEvents.Count.AssertEqual(1, "Should have received our trade");
		tradeEvents.Count(e => e.trade.Trade.Price == 100.5m).AssertEqual(1, "Should have our trade at 100.5");

		// Verify we did NOT receive trades from other orders
		tradeEvents.Count(e => e.trade.Trade.Price == 50m).AssertEqual(0, "Should NOT have trade from other order at 50");
	}

	[TestMethod]
	[Timeout(6000, CooperativeCancellation = true)]
	public async Task Connector_RegisterOrderAsync_FullLifecycle_AllStatesAndTrades()
	{
		using var connector = new TestConnector();
		var adapter = new MockAdapter(connector.TransactionIdGenerator);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);

		var security = new Security { Id = "SBER@TQBR" };
		await connector.SendOutMessageAsync(security.ToMessage(), CancellationToken);

		var order = new Order
		{
			Security = security,
			Portfolio = new Portfolio { Name = "TestPortfolio" },
			Price = 250,
			Volume = 100,
			Side = Sides.Buy,
		};

		var events = new List<(Order order, MyTrade trade)>();

		var enumTask = Task.Run(async () =>
		{
			await foreach (var evt in connector.RegisterOrderAndWaitAsync(order).WithCancellation(CancellationToken))
				events.Add(evt);
		}, CancellationToken);

		await Helper.WaitUntilAsync(() => adapter.LastOrderTransactionId != 0, CancellationToken);

		var transId = adapter.LastOrderTransactionId;

		// 1. Order pending
		await adapter.SimulateOrderExecution(transId, CancellationToken, OrderStates.Pending);

		// 2. Order accepted and active
		await adapter.SimulateOrderExecution(transId, CancellationToken, OrderStates.Active, orderId: 12345);

		// 3. First partial fill - 30 units
		await adapter.SimulateOrderExecution(transId, CancellationToken, orderId: 12345, tradePrice: 249.5m, tradeVolume: 30, tradeId: 3001);

		// 4. Second partial fill - 50 units
		await adapter.SimulateOrderExecution(transId, CancellationToken, orderId: 12345, tradePrice: 249.8m, tradeVolume: 50, tradeId: 3002);

		// 5. Final fill - 20 units
		await adapter.SimulateOrderExecution(transId, CancellationToken, orderId: 12345, tradePrice: 250.0m, tradeVolume: 20, tradeId: 3003);

		// 6. Order complete
		await adapter.SimulateOrderExecution(transId, CancellationToken, OrderStates.Done, orderId: 12345);

		await enumTask.WithCancellation(CancellationToken);

		// Connector fires multiple events for order updates and trades.
		// Trade fills with HasOrderInfo=true trigger both OrderReceived and OwnTradeReceived.
		// Two distinct Pending OrderReceived fire: the None->Pending registration and the
		// explicit Pending execution simulated at step 1.
		// regPending(1) + Pending(1) + Active(1) + Trade1(2) + Trade2(2) + Trade3(2) + Done(1) = 10
		events.Count.AssertEqual(10, "Should receive events for states and trades");

		// Verify final order state
		AreEqual(OrderStates.Done, order.State);
		AreEqual(12345L, order.Id);

		// Verify we received all 3 trades
		var tradeEvents = events.Where(e => e.trade != null).ToList();
		tradeEvents.Count.AssertEqual(3, "Should have received all 3 trades");

		// Verify trade prices
		var tradePrices = tradeEvents.Select(e => e.trade.Trade.Price).ToList();
		tradePrices.AssertContains(249.5m);
		tradePrices.AssertContains(249.8m);
		tradePrices.AssertContains(250.0m);

		// Verify total volume traded = 100
		var totalVolume = tradeEvents.Sum(e => e.trade.Trade.Volume);
		AreEqual(100m, totalVolume);
	}

	#endregion

	#region ConnectAndDownloadAsync Tests

	[TestMethod]
	public async Task RecordingMessageAdapter_SubscriptionDoesNotInvalidateActiveReader()
	{
		using var adapter = new RecordingMessageAdapter();
		await adapter.SendInMessageAsync(new ConnectMessage(), CancellationToken);

		using var reader = adapter.InMessages.GetEnumerator();
		IsTrue(reader.MoveNext());

		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Ticks,
			SecurityId = Helper.CreateSecurityId(),
			IsSubscribe = true,
			TransactionId = 1,
		};
		await adapter.SendInMessageAsync(subscription, CancellationToken);

		IsFalse(reader.MoveNext());
		AreSame(subscription, adapter.InMessages[1]);
	}

	[TestMethod]
	public void ConnectAndDownloadAsync_NullAdapter_Throws()
	{
		IMessageAdapter adapter = null;
		var subscription = new MarketDataMessage { DataType2 = DataType.Ticks };

		Throws<ArgumentNullException>(() => adapter.ConnectAndDownloadAsync<ExecutionMessage>(subscription));
	}

	[TestMethod]
	public void ConnectAndDownloadAsync_NullSubscription_Throws()
	{
		var adapter = new RecordingMessageAdapter();

		Throws<ArgumentNullException>(() => adapter.ConnectAndDownloadAsync<ExecutionMessage>(null));
	}

	[TestMethod]
	public async Task ConnectAndDownloadAsync_ConnectsSubscribesAndDisconnects()
	{
		var adapter = new RecordingMessageAdapter();
		var secId = Helper.CreateSecurityId();
		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Ticks,
			SecurityId = secId,
			IsSubscribe = true,
		};

		var messages = new List<ExecutionMessage>();

		// Start enumeration in background
		var enumerationTask = Task.Run(async () =>
		{
			await foreach (var msg in adapter.ConnectAndDownloadAsync<ExecutionMessage>(subscription).WithCancellation(CancellationToken))
				messages.Add(msg);
		}, CancellationToken);

		// Wait for connect message
		await Helper.WaitUntilAsync(() => adapter.InMessages.OfType<ConnectMessage>().Any(), TimeSpan.FromSeconds(5), CancellationToken);

		// Emit connect response
		await adapter.SendOutMessageAsync(new ConnectMessage(), CancellationToken);

		// Wait for subscription message
		await Helper.WaitUntilAsync(() => adapter.InMessages.OfType<MarketDataMessage>().Any(), TimeSpan.FromSeconds(5), CancellationToken);

		var subMsg = adapter.InMessages.OfType<MarketDataMessage>().First();
		var subId = subMsg.TransactionId;

		// Emit subscription response
		await adapter.SendOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = subId }, CancellationToken);

		// Emit data messages
		var tick1 = new ExecutionMessage
		{
			DataTypeEx = DataType.Ticks,
			SecurityId = secId,
			TradePrice = 100,
			SubscriptionId = subId,
		};
		var tick2 = new ExecutionMessage
		{
			DataTypeEx = DataType.Ticks,
			SecurityId = secId,
			TradePrice = 101,
			SubscriptionId = subId,
		};

		await adapter.SendOutMessageAsync(tick1, CancellationToken);
		await adapter.SendOutMessageAsync(tick2, CancellationToken);

		// Emit subscription finished
		await adapter.SendOutMessageAsync(new SubscriptionFinishedMessage { OriginalTransactionId = subId }, CancellationToken);

		// Wait for enumeration to complete
		await enumerationTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);

		// Verify messages received
		messages.Count.AssertEqual(2);
		messages[0].TradePrice.AssertEqual(100);
		messages[1].TradePrice.AssertEqual(101);

		// Verify disconnect was sent
		adapter.InMessages.OfType<DisconnectMessage>().Count().AssertEqual(1);
	}

	[TestMethod]
	public async Task ConnectAndDownloadAsync_OnCancellation_Disconnects()
	{
		var adapter = new RecordingMessageAdapter();
		var secId = Helper.CreateSecurityId();
		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Ticks,
			SecurityId = secId,
			IsSubscribe = true,
		};

		using var cts = new CancellationTokenSource();
		var firstMessage = AsyncHelper.CreateTaskCompletionSource<ExecutionMessage>();

		// Start enumeration in background
		var enumerationTask = Task.Run(async () =>
		{
			await foreach (var msg in adapter.ConnectAndDownloadAsync<ExecutionMessage>(subscription).WithCancellation(cts.Token))
				firstMessage.TrySetResult(msg);
		}, CancellationToken);

		// Wait for connect message
		await Helper.WaitUntilAsync(() => adapter.InMessages.OfType<ConnectMessage>().Any(), TimeSpan.FromSeconds(5), CancellationToken);

		// Emit connect response
		await adapter.SendOutMessageAsync(new ConnectMessage(), CancellationToken);

		// Wait for subscription message
		await Helper.WaitUntilAsync(() => adapter.InMessages.OfType<MarketDataMessage>().Any(), TimeSpan.FromSeconds(5), CancellationToken);

		var subMsg = adapter.InMessages.OfType<MarketDataMessage>().First();
		var subId = subMsg.TransactionId;

		// Emit subscription response
		await adapter.SendOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = subId }, CancellationToken);

		// Emit one data message
		await adapter.SendOutMessageAsync(new ExecutionMessage
		{
			DataTypeEx = DataType.Ticks,
			SecurityId = secId,
			TradePrice = 100,
			SubscriptionId = subId,
		}, CancellationToken);

		var received = await firstMessage.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);
		received.TradePrice.AssertEqual(100);

		// Cancel
		cts.Cancel();

		// Wait for enumeration to complete
		try
		{
			await enumerationTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken);
		}
		catch (OperationCanceledException)
		{
			// Expected
		}

		// Verify disconnect was sent
		await Helper.WaitUntilAsync(() => adapter.InMessages.OfType<DisconnectMessage>().Any(), TimeSpan.FromSeconds(5), CancellationToken);
		adapter.InMessages.OfType<DisconnectMessage>().Count().AssertEqual(1);
	}

	[TestMethod]
	public async Task ConnectAndDownloadAsync_OnConnectError_Throws()
	{
		var adapter = new RecordingMessageAdapter();
		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Ticks,
			SecurityId = Helper.CreateSecurityId(),
		};

		// Start enumeration in background
		var enumerationTask = Task.Run(async () =>
		{
			await foreach (var _ in adapter.ConnectAndDownloadAsync<ExecutionMessage>(subscription).WithCancellation(CancellationToken))
			{
				// Should not get here
			}
		}, CancellationToken);

		// Wait for connect message
		await Helper.WaitUntilAsync(() => adapter.InMessages.OfType<ConnectMessage>().Any(), TimeSpan.FromSeconds(5), CancellationToken);

		// Emit connect error
		await adapter.SendOutMessageAsync(new ConnectMessage { Error = new InvalidOperationException("Connection failed") }, CancellationToken);

		// Verify exception is thrown
		await ThrowsAsync<InvalidOperationException>(async () => await enumerationTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken));
	}

	[TestMethod]
	public async Task ConnectAndDownloadAsync_OnSubscriptionError_ThrowsAndDisconnects()
	{
		var adapter = new RecordingMessageAdapter();
		var subscription = new MarketDataMessage
		{
			DataType2 = DataType.Ticks,
			SecurityId = Helper.CreateSecurityId(),
		};

		// Start enumeration in background
		var enumerationTask = Task.Run(async () =>
		{
			await foreach (var _ in adapter.ConnectAndDownloadAsync<ExecutionMessage>(subscription).WithCancellation(CancellationToken))
			{
				// Should not get here
			}
		}, CancellationToken);

		// Wait for connect message
		await Helper.WaitUntilAsync(() => adapter.InMessages.OfType<ConnectMessage>().Any(), TimeSpan.FromSeconds(5), CancellationToken);

		// Emit connect response
		await adapter.SendOutMessageAsync(new ConnectMessage(), CancellationToken);

		// Wait for subscription message
		await Helper.WaitUntilAsync(() => adapter.InMessages.OfType<MarketDataMessage>().Any(), TimeSpan.FromSeconds(5), CancellationToken);

		var subMsg = adapter.InMessages.OfType<MarketDataMessage>().First();
		var subId = subMsg.TransactionId;

		// Emit subscription error
		await adapter.SendOutMessageAsync(new SubscriptionResponseMessage
		{
			OriginalTransactionId = subId,
			Error = new InvalidOperationException("Subscription failed")
		}, CancellationToken);

		// Verify exception is thrown
		await ThrowsAsync<InvalidOperationException>(async () => await enumerationTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken));

		// Verify disconnect was sent (finally block should execute)
		await Helper.WaitUntilAsync(() => adapter.InMessages.OfType<DisconnectMessage>().Any(), TimeSpan.FromSeconds(5), CancellationToken);
		adapter.InMessages.OfType<DisconnectMessage>().Count().AssertEqual(1);
	}

	#endregion

	#region Connector release

	private sealed class RecordingAdapter : MessageAdapter
	{
		private readonly TaskCompletionSource _disconnectGate;

		public RecordingAdapter(IdGenerator transactionIdGenerator, bool holdDisconnect)
			: base(transactionIdGenerator)
		{
			this.AddMarketDataSupport();
			this.AddTransactionalSupport();

			if (holdDisconnect)
				_disconnectGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
		}

		public override bool UseInChannel => false;
		public override bool UseOutChannel => false;

		public ConcurrentQueue<MessageTypes> Received { get; } = [];

		public void ReleaseDisconnect() => _disconnectGate.TrySetResult();

		protected override async ValueTask OnSendInMessageAsync(Message message, CancellationToken cancellationToken)
		{
			Received.Enqueue(message.Type);

			switch (message.Type)
			{
				case MessageTypes.Connect:
					await SendOutMessageAsync(new ConnectMessage(), cancellationToken);
					break;

				case MessageTypes.Disconnect:
					if (_disconnectGate is not null)
						await _disconnectGate.Task;

					await SendOutMessageAsync(new DisconnectMessage(), cancellationToken);
					break;
			}
		}

		public override ValueTask<IMessageAdapter> CloneAsync(CancellationToken cancellationToken)
			=> new(new RecordingAdapter(TransactionIdGenerator, _disconnectGate is not null));
	}

	private async Task<(TestConnector connector, RecordingAdapter adapter)> CreateConnectedAsync(bool holdDisconnect)
	{
		var connector = new TestConnector();
		var adapter = new RecordingAdapter(connector.TransactionIdGenerator, holdDisconnect);
		connector.Adapter.InnerAdapters.Add(adapter);

		await connector.ConnectAsync(CancellationToken);
		connector.ConnectionState.AssertEqual(ConnectionStates.Connected);

		adapter.Received.Clear();

		return (connector, adapter);
	}

	/// <summary>
	/// The release sends a disconnect and then waits for the adapter to take it. Awaited, it has to
	/// stay pending for as long as the adapter holds the disconnect - not block the caller, and not
	/// report the connector released before it is.
	/// </summary>
	[TestMethod]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task Connector_DisposeAsync_WaitsForWhatTheReleaseSends()
	{
		var (connector, adapter) = await CreateConnectedAsync(holdDisconnect: true);

		var releasing = connector.DisposeAsync().AsTask();

		releasing.IsCompleted.AssertFalse("the adapter has not let the disconnect through yet");
		connector.IsDisposed.AssertFalse("a connector whose release is still going on is not released");
		connector.IsDisposeStarted.AssertTrue();

		// a release asked for again while the first one is going on has nothing to do and nothing to wait for
		connector.Dispose();
		connector.Released.Count.AssertEqual(1, "the release that is going on must not be started a second time");

		adapter.ReleaseDisconnect();
		await releasing.WaitAsync(CancellationToken);

		connector.IsDisposed.AssertTrue();
		connector.Released.Count.AssertEqual(2, "the release has to run once");
		adapter.Received.ToArray().AssertEqual(new[] { MessageTypes.Disconnect, MessageTypes.Reset },
			"the connector disconnects and then tells its adapters to take themselves apart");
	}

	/// <summary>
	/// Blocking and awaiting are two ways of waiting for one release: a class derived from the connector
	/// releases what is its own in a single place, and both ways have to go through it and send the same.
	/// </summary>
	[TestMethod]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task Connector_Dispose_BlockingAndAwaitingRunTheSameRelease()
	{
		var (awaited, awaitedAdapter) = await CreateConnectedAsync(holdDisconnect: false);
		var (blocked, blockedAdapter) = await CreateConnectedAsync(holdDisconnect: false);

		await awaited.DisposeAsync();
		blocked.Dispose();

		awaited.IsDisposed.AssertTrue();
		blocked.IsDisposed.AssertTrue();

		var expected = new[] { "before the connector", "after the connector" };

		awaited.Released.ToArray().AssertEqual(expected, "the awaited release has to run what the derived connector releases");
		blocked.Released.ToArray().AssertEqual(expected, "the blocking release has to run what the derived connector releases");

		awaitedAdapter.Received.ToArray().AssertEqual(blockedAdapter.Received.ToArray(), "both releases have to send the same messages");
	}

	/// <summary>
	/// A connector is released once, whichever way is asked first and however many times.
	/// </summary>
	[TestMethod]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task Connector_Dispose_ReleasesOnce()
	{
		var (awaitedFirst, _) = await CreateConnectedAsync(holdDisconnect: false);

		await awaitedFirst.DisposeAsync();
		await awaitedFirst.DisposeAsync();
		awaitedFirst.Dispose();

		awaitedFirst.Released.Count.AssertEqual(2, "the release has to run once");

		var (blockedFirst, _) = await CreateConnectedAsync(holdDisconnect: false);

		blockedFirst.Dispose();
		await blockedFirst.DisposeAsync();

		blockedFirst.Released.Count.AssertEqual(2, "the release has to run once");
	}

	/// <summary>
	/// A connector that was never connected has nothing to disconnect from: all its release sends is
	/// the message that takes the adapters apart. A connected one sends the disconnect before it.
	/// </summary>
	[TestMethod]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task Connector_DisposeAsync_NotConnected_SendsNoDisconnect()
	{
		var idle = new TestConnector();
		idle.RecordWhatIsSent();

		await idle.DisposeAsync();

		idle.IsDisposed.AssertTrue();
		idle.Sent.ToArray().AssertEqual(new[] { MessageTypes.Reset }, "a connector that is not connected only takes its adapters apart");

		var (connected, _) = await CreateConnectedAsync(holdDisconnect: false);
		connected.RecordWhatIsSent();

		await connected.DisposeAsync();

		// a connected one takes its subscriptions down and disconnects before that
		connected.Sent.Count(t => t == MessageTypes.Disconnect).AssertEqual(1);
		connected.Sent.Count(t => t == MessageTypes.Reset).AssertEqual(1);
		connected.Sent[^1].AssertEqual(MessageTypes.Reset, "taking the adapters apart is the last thing the release sends");
	}

	/// <summary>
	/// A strategy or an application holds a connector by <see cref="IConnector"/> and has to be able to
	/// release it by await without knowing the class behind it.
	/// </summary>
	[TestMethod]
	[Timeout(10_000, CooperativeCancellation = true)]
	public async Task Connector_DisposeAsync_HeldByItsInterface_ReleasesByAwait()
	{
		var (connector, _) = await CreateConnectedAsync(holdDisconnect: false);
		IConnector held = connector;

		await held.DisposeAsync();

		connector.IsDisposed.AssertTrue();
		connector.Released.Count.AssertEqual(2, "the release has to go through the chain of the connector");
	}

	#endregion
}
