namespace StockSharp.Tests;

[TestClass]
public class SubscriptionOnlineManagerTests : BaseTestClass
{
	[TestMethod]
	public async Task BoundedCandleHistoryIsNotRoutedToTheLiveSubscriptionForTheSamePair()
	{
		var state = new SubscriptionOnlineManagerState();
		var manager = new SubscriptionOnlineManager(new TestReceiver(), _ => true, state);
		var security = Helper.CreateSecurityId();
		var period = TimeSpan.FromMinutes(30);
		var boundary = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
		var live = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 1,
			SecurityId = security,
			DataType2 = period.TimeFrame(),
			From = boundary,
		};
		await manager.ProcessInMessageAsync(live, CancellationToken);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 1 }, CancellationToken);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 1 }, CancellationToken);

		var page = live.TypedClone();
		page.TransactionId = 2;
		page.From = boundary.AddDays(-10);
		page.To = boundary.AddTicks(-1);
		await manager.ProcessInMessageAsync(page, CancellationToken);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 2 }, CancellationToken);
		var bar = new TimeFrameCandleMessage
		{
			SecurityId = security,
			TypedArg = period,
			OriginalTransactionId = 2,
			OpenTime = boundary - period,
			State = CandleStates.Finished,
		};
		var (history, _) = await manager.ProcessOutMessageAsync(bar, CancellationToken);
		AreEqual(2L, history.GetAnsweredSubscriptionIds().Single());

		await manager.ProcessOutMessageAsync(new SubscriptionFinishedMessage { OriginalTransactionId = 2 }, CancellationToken);
		IsFalse(state.ContainsSkipSubscription(2));
		var update = new TimeFrameCandleMessage { SecurityId = security, TypedArg = period, OpenTime = boundary };
		var (current, _) = await manager.ProcessOutMessageAsync(update, CancellationToken);
		AreEqual(1L, current.GetAnsweredSubscriptionIds().Single());
	}

	/// <summary>
	/// A subscriber joining a stream that is not itself online yet is acknowledged at once, but goes
	/// online with the stream, not before it: until the venue has confirmed the shared subscription
	/// it may still be refused, and "online" followed by an error is not a sequence a caller can act on.
	/// </summary>
	[TestMethod]
	public async Task Subscribe_SecondSubscription_JoinsAndGoesOnlineWithTheStream()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		var first = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};

		var (toInner, toOut) = await manager.ProcessInMessageAsync(first, token);
		toInner.Length.AssertEqual(1);
		toInner[0].AssertSame(first);
		toOut.Length.AssertEqual(0);

		var second = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 2,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};

		var secondResult = await manager.ProcessInMessageAsync(second, token);
		secondResult.toInner.Length.AssertEqual(0);

		secondResult.toOut.OfType<SubscriptionResponseMessage>().Single().OriginalTransactionId.AssertEqual(2);
		secondResult.toOut.OfType<SubscriptionOnlineMessage>().Count(m => m.OriginalTransactionId == 2)
			.AssertEqual(0, "the stream it joined has not been confirmed yet, so neither is it online");

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 1 }, token);

		var (_, extraOut) = await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 1 }, token);

		extraOut.OfType<SubscriptionOnlineMessage>().Count(m => m.OriginalTransactionId == 2)
			.AssertEqual(1, "the joined subscriber goes online when the stream does");
	}

	[TestMethod]
	public async Task SubscriptionError_ShouldNotifyJoinedSubscribers()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 2,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		var error = new SubscriptionResponseMessage
		{
			OriginalTransactionId = 1,
			Error = new InvalidOperationException("boom"),
		};

		var (forward, extraOut) = await manager.ProcessOutMessageAsync(error, token);

		extraOut.OfType<SubscriptionResponseMessage>().Count(msg => msg.OriginalTransactionId == 2 && msg.Error != null).AssertEqual(1);
	}

	[TestMethod]
	public async Task DuplicateSubscriberId_IsRejectedWithoutReplacingOriginal()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var originalSecurity = Helper.CreateSecurityId();

		var (firstInner, _) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 1,
			SecurityId = originalSecurity,
			DataType2 = DataType.Ticks,
		}, token);

		firstInner.Length.AssertEqual(1);

		var (duplicateInner, duplicateOut) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 1,
			SecurityId = new SecurityId { SecurityCode = "OTHER", BoardCode = BoardCodes.Test },
			DataType2 = DataType.Level1,
		}, token);

		duplicateInner.Length.AssertEqual(0, "a duplicate transaction id must not open another upstream subscription");
		var error = duplicateOut.OfType<SubscriptionResponseMessage>().Single();
		error.OriginalTransactionId.AssertEqual(1);
		error.Error.AssertNotNull();

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 1 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 1 }, token);

		var data = new ExecutionMessage
		{
			SecurityId = originalSecurity,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 100m,
			TradeVolume = 1m,
			OriginalTransactionId = 1,
		};

		var (forward, _) = await manager.ProcessOutMessageAsync(data, token);

		forward.AssertNotNull("rejecting the duplicate must leave the original subscription registered");
		((ISubscriptionIdMessage)forward).GetSubscriptionIds().SequenceEqual([1L]).AssertTrue();
	}

	[TestMethod]
	public async Task HistLiveChildUnsubscribe_CancelsItsUpstreamHistoryRequest()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;
		var secId = Helper.CreateSecurityId();

		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		var (historyInner, _) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 200,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
			From = logReceiver.CurrentTime.AddDays(-1),
		}, token);

		historyInner.Length.AssertEqual(1, "the joined subscriber has its own upstream history request");

		var (unsubscribeInner, unsubscribeOut) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = false,
			TransactionId = 201,
			OriginalTransactionId = 200,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		unsubscribeOut.Length.AssertEqual(0, "the upstream request owns the unsubscribe response");
		var unsubscribe = unsubscribeInner.OfType<MarketDataMessage>().Single();
		unsubscribe.IsSubscribe.AssertFalse();
		unsubscribe.TransactionId.AssertEqual(201);
		unsubscribe.OriginalTransactionId.AssertEqual(200);
	}

	#region Subscription Joining — No Duplicate Inner Requests

	[TestMethod]
	public async Task SecondSubscribe_WhenFirstAlreadyOnline_DoesNotGoToInner()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription — fully online
		var first = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};
		var (toInner1, _) = await manager.ProcessInMessageAsync(first, token);
		toInner1.Length.AssertEqual(1, "First subscribe should go to inner");

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 1 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 1 }, token);

		// Second subscription — same DataType + SecurityId
		var second = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 2,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};
		var (toInner2, toOut2) = await manager.ProcessInMessageAsync(second, token);

		toInner2.Length.AssertEqual(0, "Second subscribe must NOT go to inner when first is already online");
		toOut2.OfType<SubscriptionResponseMessage>().Single().OriginalTransactionId.AssertEqual(2);
		toOut2.OfType<SubscriptionOnlineMessage>().Single().OriginalTransactionId.AssertEqual(2);
	}

	[TestMethod]
	public async Task SecondSubscribe_WhenFirstActive_DoesNotGoToInner()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription — active (response received, but no online yet)
		var first = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};
		await manager.ProcessInMessageAsync(first, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 1 }, token);
		// NOTE: no SubscriptionOnlineMessage yet — subscription is "active" but not "online"

		// Second subscription — same DataType + SecurityId
		var second = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 2,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};
		var (toInner2, toOut2) = await manager.ProcessInMessageAsync(second, token);

		toInner2.Length.AssertEqual(0, "Second subscribe must NOT go to inner when first is active (waiting for online)");
	}

	[TestMethod]
	public async Task SecondSubscribe_WhenFirstPending_DoesNotGoToInner()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription — pending (no response at all)
		var first = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};
		await manager.ProcessInMessageAsync(first, token);
		// NOTE: no response, no online — subscription is "pending"

		// Second subscription — same DataType + SecurityId
		var second = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 2,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};
		var (toInner2, toOut2) = await manager.ProcessInMessageAsync(second, token);

		toInner2.Length.AssertEqual(0, "Second subscribe must NOT go to inner when first is pending");
	}

	#endregion

	#region Subscription Joining — Pending IDs in Data Messages

	[TestMethod]
	public async Task DataMessage_WhenFirstActive_SecondJoined_ContainsBothIds()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription — active (response received, no online yet)
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);

		// Second subscription joins
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 101,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		// Data arrives from inner adapter (before online!) with first subscription ID
		var dataMessage = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 100m,
			TradeVolume = 10m,
		};
		dataMessage.OriginalTransactionId = 100;

		var (forward, _) = await manager.ProcessOutMessageAsync(dataMessage, token);
		forward.AssertNotNull("Data should be forwarded");
		var ids = ((ISubscriptionIdMessage)forward).GetSubscriptionIds();
		ids.Count(id => id == 100).AssertEqual(1, "Should contain first (active) subscription ID");
		ids.Count(id => id == 101).AssertEqual(1, "Should contain second (joined/pending) subscription ID");
	}

	[TestMethod]
	public async Task DataMessage_WhenFirstPending_SecondJoined_ContainsBothIds()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription — pending (no response at all)
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		// Second subscription joins
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 101,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		// Data arrives from inner adapter (before any response!) with first subscription ID
		var dataMessage = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 100m,
			TradeVolume = 10m,
		};
		dataMessage.OriginalTransactionId = 100;

		var (forward, _) = await manager.ProcessOutMessageAsync(dataMessage, token);
		forward.AssertNotNull("Data should be forwarded");
		var ids = ((ISubscriptionIdMessage)forward).GetSubscriptionIds();
		ids.Count(id => id == 100).AssertEqual(1, "Should contain first (pending) subscription ID");
		ids.Count(id => id == 101).AssertEqual(1, "Should contain second (joined/pending) subscription ID");
	}

	[TestMethod]
	public async Task OnlineMessage_WhenSecondJoined_SecondGetsOnlineToo()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription — pending
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		// Second subscription joins while first is pending
		var (_, toOut2) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 101,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		// Response for first
		var (_, extraOnResp) = await manager.ProcessOutMessageAsync(
			new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);

		// Online for first
		var (_, extraOnOnline) = await manager.ProcessOutMessageAsync(
			new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Second subscription should have received response + online
		// Either immediately on join (toOut2) or when first goes online (extraOnResp/extraOnOnline)
		var allExtra = toOut2.Concat(extraOnResp).Concat(extraOnOnline).ToArray();

		allExtra.OfType<SubscriptionResponseMessage>()
			.Count(m => m.OriginalTransactionId == 101)
			.AssertEqual(1, "Second (joined) subscription should get SubscriptionResponseMessage");

		allExtra.OfType<SubscriptionOnlineMessage>()
			.Count(m => m.OriginalTransactionId == 101)
			.AssertEqual(1, "Second (joined) subscription should get SubscriptionOnlineMessage");
	}

	[TestMethod]
	public async Task ErrorMessage_WhenSecondJoined_BothGetError()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription — pending
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		// Second subscription joins while first is pending
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 101,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		// Error comes for first
		var (forward, extraOut) = await manager.ProcessOutMessageAsync(
			new SubscriptionResponseMessage
			{
				OriginalTransactionId = 100,
				Error = new InvalidOperationException("test error"),
			}, token);

		// Both subscriptions should get error notification
		var allMessages = new List<Message>();
		if (forward != null) allMessages.Add(forward);
		allMessages.AddRange(extraOut);

		allMessages.OfType<SubscriptionResponseMessage>()
			.Count(m => m.OriginalTransactionId == 100 && m.Error != null)
			.AssertEqual(1, "First subscription should get error");

		allMessages.OfType<SubscriptionResponseMessage>()
			.Count(m => m.OriginalTransactionId == 101 && m.Error != null)
			.AssertEqual(1, "Second (joined) subscription should also get error");
	}

	#endregion

	#region Subscribe/Unsubscribe Multiple Cycles Tests

	[TestMethod]
	public async Task SubscribeUnsubscribeResubscribe_WorksCorrectly()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// Subscribe
		var subscribe1 = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};

		var (toInner1, toOut1) = await manager.ProcessInMessageAsync(subscribe1, token);
		toInner1.Length.AssertEqual(1);
		toOut1.Length.AssertEqual(0);

		// Confirm subscription (response + online)
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Unsubscribe
		var unsubscribe = new MarketDataMessage
		{
			IsSubscribe = false,
			TransactionId = 101,
			OriginalTransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};

		var (toInner2, toOut2) = await manager.ProcessInMessageAsync(unsubscribe, token);
		toInner2.Length.AssertEqual(1); // Unsubscribe sent to inner

		// Resubscribe with new transaction ID
		var subscribe2 = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 102,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};

		var (toInner3, toOut3) = await manager.ProcessInMessageAsync(subscribe2, token);
		toInner3.Length.AssertEqual(1); // New subscription sent to inner
		toOut3.Length.AssertEqual(0);
	}

	[TestMethod]
	public async Task Unsubscribe_PreservesCurrentRequestTime()
	{
		var manager = new SubscriptionOnlineManager(new TestReceiver(), _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;
		var secId = Helper.CreateSecurityId();
		var subscribeTime = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
		var unsubscribeTime = subscribeTime.AddMinutes(1);

		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
			LocalTime = subscribeTime,
		}, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		var (toInner, _) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = false,
			TransactionId = 101,
			OriginalTransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
			LocalTime = unsubscribeTime,
		}, token);

		toInner.Single().LocalTime.AssertEqual(unsubscribeTime,
			"The upstream unsubscribe must carry the time of the current command, not the stored opener time");
	}

	[TestMethod]
	public async Task MultipleSubscriptions_AllActiveNoneActiveSomeActive()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId1 = new SecurityId { SecurityCode = "SEC1", BoardCode = "BOARD" };
		var secId2 = new SecurityId { SecurityCode = "SEC2", BoardCode = "BOARD" };
		var secId3 = new SecurityId { SecurityCode = "SEC3", BoardCode = "BOARD" };

		// Subscribe to all three
		var secIds = new[] { secId1, secId2, secId3 };
		for (int i = 0; i < 3; i++)
		{
			var subscribe = new MarketDataMessage
			{
				IsSubscribe = true,
				TransactionId = 100 + i,
				SecurityId = secIds[i],
				DataType2 = DataType.Ticks,
			};
			await manager.ProcessInMessageAsync(subscribe, token);
			await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 + i }, token);
			await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 + i }, token);
		}

		// Unsubscribe from all
		for (int i = 0; i < 3; i++)
		{
			var unsubscribe = new MarketDataMessage
			{
				IsSubscribe = false,
				TransactionId = 200 + i,
				OriginalTransactionId = 100 + i,
				SecurityId = secIds[i],
				DataType2 = DataType.Ticks,
			};
			await manager.ProcessInMessageAsync(unsubscribe, token);
		}

		// Resubscribe only to the second one
		var resubscribe = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 300,
			SecurityId = secId2,
			DataType2 = DataType.Ticks,
		};

		var (toInner, toOut) = await manager.ProcessInMessageAsync(resubscribe, token);
		toInner.Length.AssertEqual(1);
		toOut.Length.AssertEqual(0);
	}

	[TestMethod]
	public async Task RapidSubscribeUnsubscribeCycles_HandlesCorrectly()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();
		var transId = 100L;

		// 5 rapid cycles
		for (int cycle = 0; cycle < 5; cycle++)
		{
			// Subscribe
			var subscribe = new MarketDataMessage
			{
				IsSubscribe = true,
				TransactionId = transId++,
				SecurityId = secId,
				DataType2 = DataType.Ticks,
			};
			var (toInnerSub, toOutSub) = await manager.ProcessInMessageAsync(subscribe, token);
			toInnerSub.Length.AssertEqual(1);

			var subTransId = subscribe.TransactionId;
			await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = subTransId }, token);
			await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = subTransId }, token);

			// Unsubscribe
			var unsubscribe = new MarketDataMessage
			{
				IsSubscribe = false,
				TransactionId = transId++,
				OriginalTransactionId = subTransId,
				SecurityId = secId,
				DataType2 = DataType.Ticks,
			};
			await manager.ProcessInMessageAsync(unsubscribe, token);
		}

		// Final subscription should work
		var finalSubscribe = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = transId++,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};

		var (toInner, toOut) = await manager.ProcessInMessageAsync(finalSubscribe, token);
		toInner.Length.AssertEqual(1);
		toOut.Length.AssertEqual(0);
	}

	[TestMethod]
	public async Task UnsubscribeNonExistent_ReturnsError()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var unsubscribe = new MarketDataMessage
		{
			IsSubscribe = false,
			TransactionId = 100,
			OriginalTransactionId = 999, // Non-existent
			SecurityId = Helper.CreateSecurityId(),
			DataType2 = DataType.Ticks,
		};

		var (toInner, toOut) = await manager.ProcessInMessageAsync(unsubscribe, token);

		toInner.Length.AssertEqual(0);
		toOut.Length.AssertEqual(1);
		toOut[0].Type.AssertEqual(MessageTypes.SubscriptionResponse);
		var response = (SubscriptionResponseMessage)toOut[0];
		response.Error.AssertNotNull();
		// The error must answer the unsubscribe request itself (TransactionId = 100),
		// not the non-existent subscription id (999) — otherwise the Connector cannot match it.
		response.OriginalTransactionId.AssertEqual(100);
	}

	[TestMethod]
	public async Task UnsubscribeAfterFinished_IsAnsweredLocally()
	{
		var manager = new SubscriptionOnlineManager(new TestReceiver(), _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;
		var secId = Helper.CreateSecurityId();

		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 1 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionFinishedMessage { OriginalTransactionId = 1 }, token);

		var (toInner, toOut) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = false,
			TransactionId = 2,
			OriginalTransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		toInner.Length.AssertEqual(0, "a finished upstream stream has nothing left to cancel");
		var response = toOut.OfType<SubscriptionResponseMessage>().Single();
		response.OriginalTransactionId.AssertEqual(2);
		response.Error.AssertNull();
	}

	/// <summary>
	/// A subscription ends with the connection. An unsubscribe that was already on its way when the adapter
	/// disconnected is answered here: there is nothing left upstream to give up, and it is not an error.
	/// </summary>
	[TestMethod]
	public async Task UnsubscribeAfterDisconnect_IsAnsweredLocally()
	{
		var manager = new SubscriptionOnlineManager(new TestReceiver(), _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;
		var secId = Helper.CreateSecurityId();

		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Level1,
		}, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 1 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 1 }, token);

		// A second holder joins the same stream, as two Level1 subscriptions of one strategy do.
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 3,
			SecurityId = secId,
			DataType2 = DataType.Level1,
		}, token);

		await manager.ProcessOutMessageAsync(new DisconnectMessage(), token);

		var (toInner, toOut) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = false,
			TransactionId = 2,
			OriginalTransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Level1,
		}, token);

		toInner.Length.AssertEqual(0, "a stream that ended with the connection has nothing left to cancel");
		var response = toOut.OfType<SubscriptionResponseMessage>().Single();
		response.OriginalTransactionId.AssertEqual(2);
		response.Error.AssertNull("Giving up a subscription that ended with the connection is not an error.");
	}

	/// <summary>
	/// After a reconnect subscriptions are opened again under new ids, so only the connection that ended last
	/// has to be remembered, and the memory does not grow with every reconnect.
	/// </summary>
	[TestMethod]
	public void EndWithConnection_RemembersOnlyTheLastConnection()
	{
		var state = new SubscriptionOnlineManagerState();
		var key = (DataType.Level1, Helper.CreateSecurityId());

		ISubscriptionMessage Request(long id) => new MarketDataMessage { IsSubscribe = true, TransactionId = id, DataType2 = DataType.Level1 };

		state.AddSubscriber(key, 1, Request(1), () => Request(1), out _);
		state.EndWithConnection();

		state.AddSubscriber(key, 5, Request(5), () => Request(5), out _);
		state.EndWithConnection();

		state.RemoveEndedWithConnection(1).AssertFalse();
		state.RemoveEndedWithConnection(5).AssertTrue();
		state.RemoveEndedWithConnection(5).AssertFalse("an id is answered for once");
	}

	[TestMethod]
	public async Task UnsubscribeAfterError_ReturnsNotFoundBecauseTheSubscriptionWasRemoved()
	{
		var manager = new SubscriptionOnlineManager(new TestReceiver(), _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;
		var secId = Helper.CreateSecurityId();

		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage
		{
			OriginalTransactionId = 1,
			Error = new InvalidOperationException("refused"),
		}, token);

		var (toInner, toOut) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = false,
			TransactionId = 2,
			OriginalTransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		toInner.Length.AssertEqual(0);
		var response = toOut.OfType<SubscriptionResponseMessage>().Single();
		response.OriginalTransactionId.AssertEqual(2);
		response.Error.AssertNotNull("the failed subscription was already removed and must not report a false unsubscribe success");
	}

	/// <summary>
	/// The only holder of a stream gives it up before the venue has confirmed it. Answering the
	/// caller here or passing the unsubscribe on are both defensible; doing neither leaves the
	/// caller with an unanswered request and the venue still sending a stream nobody holds.
	/// </summary>
	[TestMethod]
	public async Task UnsubscribeLastSubscriber_BeforeConfirmation_IsNotDropped()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		var (toInner1, _) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		toInner1.Length.AssertEqual(1, "the stream was opened upstream");
		// no response from the venue yet

		var (toInner2, toOut2) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = false,
			TransactionId = 2,
			OriginalTransactionId = 1,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		IsTrue(toInner2.Length + toOut2.Length > 0, "an unsubscribe of the last holder must be passed on or answered, not swallowed");
	}

	#endregion

	#region Message Without Subscription Tests

	[TestMethod]
	public async Task OutMessage_WithNoSubscription_NotForwarded()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		// Create a data message with unknown subscription ID (no subscription registered)
		var dataMessage = new Level1ChangeMessage
		{
			SecurityId = Helper.CreateSecurityId(),
			ServerTime = logReceiver.CurrentTime,
		};
		dataMessage.TryAdd(Level1Fields.LastTradePrice, 100m);
		dataMessage.OriginalTransactionId = 999; // Unknown subscription ID

		var (forward, extraOut) = await manager.ProcessOutMessageAsync(dataMessage, token);

		// Message should NOT be forwarded if no subscription exists
		forward.AssertNull();
		extraOut.Length.AssertEqual(0);
	}

	[TestMethod]
	public async Task OutMessage_AfterUnsubscribe_ShouldNotReceiveData()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// Subscribe
		var subscribe = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};
		await manager.ProcessInMessageAsync(subscribe, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Verify data is routed correctly while subscribed
		var dataMessage1 = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 100m,
			TradeVolume = 10m,
		};
		dataMessage1.OriginalTransactionId = 100;

		var (forward1, _) = await manager.ProcessOutMessageAsync(dataMessage1, token);
		forward1.AssertNotNull();
		((ISubscriptionIdMessage)forward1).GetSubscriptionIds().Count(id => id == 100).AssertEqual(1);

		// Unsubscribe
		var unsubscribe = new MarketDataMessage
		{
			IsSubscribe = false,
			TransactionId = 101,
			OriginalTransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};
		await manager.ProcessInMessageAsync(unsubscribe, token);

		// After unsubscribe, data message should NOT be forwarded
		var dataMessage2 = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 101m,
			TradeVolume = 10m,
		};
		// Don't set subscription IDs - let manager handle it based on (dataType, secId) lookup

		var (forward2, _) = await manager.ProcessOutMessageAsync(dataMessage2, token);
		// Message should NOT be forwarded after unsubscribe
		forward2.AssertNull();
	}

	[TestMethod]
	public async Task OutMessage_WithOnlineSubscription_GetsCorrectIds()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// Subscribe
		var subscribe = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};
		await manager.ProcessInMessageAsync(subscribe, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Data message should get the correct subscription ID
		var dataMessage = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 100m,
			TradeVolume = 10m,
		};
		// No subscription IDs set - manager will assign based on lookup

		var (forward, _) = await manager.ProcessOutMessageAsync(dataMessage, token);
		forward.AssertNotNull();
		var ids = ((ISubscriptionIdMessage)forward).GetSubscriptionIds();
		ids.Count(id => id == 100).AssertEqual(1);
	}

	[TestMethod]
	public async Task TwoSubscriptions_SameSecuritySameDataType_DataHasBothIds()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription
		var subscribe1 = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};
		await manager.ProcessInMessageAsync(subscribe1, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Second subscription (same security, same DataType)
		var subscribe2 = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 101,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};
		await manager.ProcessInMessageAsync(subscribe2, token);
		// Second subscription joins first, gets immediate response+online (no inner call)

		// Send data message - should have BOTH subscription IDs
		var dataMessage = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 100m,
			TradeVolume = 10m,
		};
		dataMessage.OriginalTransactionId = 100; // Original from source

		var (forward, _) = await manager.ProcessOutMessageAsync(dataMessage, token);
		forward.AssertNotNull();
		var ids = ((ISubscriptionIdMessage)forward).GetSubscriptionIds();
		ids.Count(id => id == 100).AssertEqual(1, "Should contain first subscription ID");
		ids.Count(id => id == 101).AssertEqual(1, "Should contain second (joined) subscription ID");
	}

	[TestMethod]
	public async Task TwoSubscriptions_UnsubscribeFirst_DataHasOnlySecondId()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Second subscription (joins first)
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 101,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		// Verify both IDs present
		var dataMessage1 = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 100m,
			TradeVolume = 10m,
		};
		dataMessage1.OriginalTransactionId = 100;

		var (forward1, _) = await manager.ProcessOutMessageAsync(dataMessage1, token);
		var ids1 = ((ISubscriptionIdMessage)forward1).GetSubscriptionIds();
		ids1.Length.AssertEqual(2, "Should have both IDs before unsubscribe");

		// Unsubscribe FIRST subscription
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = false,
			TransactionId = 102,
			OriginalTransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		// Now data should only have second subscription ID
		var dataMessage2 = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 101m,
			TradeVolume = 10m,
		};
		dataMessage2.OriginalTransactionId = 100; // Still from source with old ID

		var (forward2, _) = await manager.ProcessOutMessageAsync(dataMessage2, token);
		forward2.AssertNotNull();
		var ids2 = ((ISubscriptionIdMessage)forward2).GetSubscriptionIds();
		ids2.Count(id => id == 100).AssertEqual(0, "Should NOT contain unsubscribed ID");
		ids2.Count(id => id == 101).AssertEqual(1, "Should contain remaining subscription ID");
	}

	#endregion

	#region Multiple Data Types Tests

	[TestMethod]
	public async Task MultipleDataTypes_SameSecurityId_IndependentSubscriptions()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// Subscribe to Level1
		var subscribeLevel1 = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Level1,
		};
		await manager.ProcessInMessageAsync(subscribeLevel1, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Subscribe to Ticks
		var subscribeTicks = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 101,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		};
		await manager.ProcessInMessageAsync(subscribeTicks, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 101 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 101 }, token);

		// Unsubscribe from Level1
		var unsubscribeLevel1 = new MarketDataMessage
		{
			IsSubscribe = false,
			TransactionId = 102,
			OriginalTransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Level1,
		};
		await manager.ProcessInMessageAsync(unsubscribeLevel1, token);

		// Ticks data should still be routed correctly
		var ticksMessage = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 100m,
			TradeVolume = 10m,
		};

		var (forward, _) = await manager.ProcessOutMessageAsync(ticksMessage, token);
		forward.AssertNotNull();
		var ids = ((ISubscriptionIdMessage)forward).GetSubscriptionIds();
		ids.Count(id => id == 101).AssertEqual(1);
	}

	#endregion

	#region Transaction Messages Tests

	/// <summary>
	/// Tests that transaction messages pass through even without explicit subscription.
	/// This is important for emulation mode where order responses come from nested adapters.
	/// </summary>
	[TestMethod]
	public async Task TransactionMessage_PassesThroughWithoutSubscription()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		// Create order execution message without any subscription
		var execMsg = new ExecutionMessage
		{
			SecurityId = Helper.CreateSecurityId(),
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Transactions,
			OrderId = 123,
			TransactionId = 456,
			OrderState = OrderStates.Active,
		};

		// Should pass through without throwing or returning null
		var (forward, extraOut) = await manager.ProcessOutMessageAsync(execMsg, token);

		// Message should be forwarded (not filtered out)
		forward.AssertNotNull("Transaction message should pass through without subscription");
	}

	/// <summary>
	/// Tests that transaction messages with OriginalTransactionId work correctly.
	/// </summary>
	[TestMethod]
	public async Task TransactionMessage_WithOriginalTransactionId_PassesThrough()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		// Create order execution message with OriginalTransactionId (order response)
		var execMsg = new ExecutionMessage
		{
			SecurityId = Helper.CreateSecurityId(),
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Transactions,
			OriginalTransactionId = 789,  // This is the order's transaction id
			OrderId = 123,
			OrderState = OrderStates.Done,
		};

		var (forward, extraOut) = await manager.ProcessOutMessageAsync(execMsg, token);

		forward.AssertNotNull("Transaction message with OriginalTransactionId should pass through");
	}

	/// <summary>
	/// Tests that transaction messages get subscription IDs when OrderStatus subscription exists.
	/// This is critical for OrderReceived events to fire in Connector.
	/// </summary>
	[TestMethod]
	public async Task TransactionMessage_WithOrderStatusSubscription_GetsSubscriptionIds()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// Subscribe to OrderStatus (like Connector.OrderLookup)
		var orderStatus = new OrderStatusMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
		};

		var (toInner, toOut) = await manager.ProcessInMessageAsync(orderStatus, token);
		toInner.Length.AssertEqual(1, "OrderStatus should be sent to inner adapter");

		// Simulate SubscriptionOnline response
		var onlineMsg = new SubscriptionOnlineMessage { OriginalTransactionId = 100 };
		await manager.ProcessOutMessageAsync(onlineMsg, token);

		// Now send ExecutionMessage with order (like from MarketEmulator)
		// This simulates order response with DIFFERENT security ID than subscription
		var execMsg = new ExecutionMessage
		{
			SecurityId = secId,  // Specific security ID
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Transactions,
			OriginalTransactionId = 200,  // Order's transaction id (not subscription id!)
			TransactionId = 200,
			OrderId = 1,
			OrderState = OrderStates.Active,
			HasOrderInfo = true,
		};

		var (forward, extraOut) = await manager.ProcessOutMessageAsync(execMsg, token);

		forward.AssertNotNull("Transaction message should pass through");

		// Critical: subscription IDs should be set so OrderReceived fires
		// The manager should find OrderStatus subscription by fallback to default secId
		var ids = ((ISubscriptionIdMessage)forward).GetSubscriptionIds();
		IsTrue(ids.Length > 0, $"Transaction should have subscription IDs, got: [{ids.Select(x => $"{x}").JoinCommaSpace()}]");
		IsTrue(ids.Contains(100), $"ID 100 should be in: [{ids.Select(x => $"{x}").JoinCommaSpace()}]");
	}

	/// <summary>
	/// Debug test to verify OrderStatus creates subscription with correct key.
	/// </summary>
	[TestMethod]
	public async Task OrderStatus_CreatesSubscriptionWithDefaultSecurityId()
	{
		var logReceiver = new TestReceiver();
		var state = new SubscriptionOnlineManagerState();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, state);
		var token = CancellationToken;

		// Subscribe to OrderStatus
		var orderStatus = new OrderStatusMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
		};

		await manager.ProcessInMessageAsync(orderStatus, token);

		// Verify subscription created with correct key
		var found = state.TryGetSubscriptionByKey((DataType.Transactions, default(SecurityId)), out var info);
		IsTrue(found, "OrderStatus subscription should be found by (Transactions, default) key");
		IsNotNull(info, "Subscription info should not be null");
		AreEqual(100, info.Subscription.TransactionId, "Subscription TransactionId should match");
	}

	/// <summary>
	/// Reproducer for the linkage break observed in MultiConnect/client1 logs:
	///   Subscribe OrderStatus(Tx=N) → RegisterOrder(Tx=R) → broker sends Active
	///   ExecutionMessage{ OrigTxId=R, TxId!=0, DataType=Transactions }.
	///
	/// On the outgoing OrderRegister, ProcessInMessageAsync calls
	/// TryAddOrderSubscription → TryAddOrderTransaction(MAIN, R), which adds a
	/// LINKED copy at <c>_subscriptionsById[R]</c>.
	///
	/// Then the incoming Active is looked up by OrigTxId=R and returns the
	/// LINKED copy (not MAIN). Inside the existing TryAddOrderTransaction call
	/// at ProcessOutMessageAsync (line 223), <c>statusInfo.Linked.Add</c> is
	/// called — and SubscriptionInfo.CheckOnLinked() throws because info has
	/// _main != null.
	///
	/// Symptom in MultiConnect log: Order stays Pending despite broker
	/// confirming Active. After cancel, Order shows as new Done — the user
	/// reads it as "filled".
	/// </summary>
	[TestMethod]
	public async Task OrderRegister_FollowedByActive_OrigTxIdEqualsRegisterTxId_DoesNotThrow()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		// 1. Subscribe to OrderStatus.
		await manager.ProcessInMessageAsync(new OrderStatusMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
		}, token);
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// 2. Send OrderRegister with TxId=R. ProcessInMessageAsync's switch on
		// MessageTypes.OrderRegister calls TryAddOrderSubscription → adds a
		// LINKED entry at _subscriptionsById[R].
		const long R = 27738195;
		await manager.ProcessInMessageAsync(new OrderRegisterMessage
		{
			TransactionId = R,
			SecurityId = Helper.CreateSecurityId(),
			Side = Sides.Buy,
			Volume = 200m,
			Price = 0.4m,
			OrderType = OrderTypes.Limit,
		}, token);

		// 3. Broker responds Active. With OrigTxId=R the lookup at line 216 in
		// ProcessOutMessageAsync returns the LINKED copy. With TxId!=0, the
		// branch at line 223 calls TryAddOrderTransaction(LINKED, X), which
		// then hits statusInfo.Linked.Add → CheckOnLinked → throws.
		var active = new ExecutionMessage
		{
			DataTypeEx = DataType.Transactions,
			HasOrderInfo = true,
			OrderState = OrderStates.Active,
			OrderId = 4991775493L,
			OriginalTransactionId = R,
			TransactionId = R + 1, // upstream-translated id, anything non-zero
			SecurityId = Helper.CreateSecurityId(),
			ServerTime = logReceiver.CurrentTime,
		};

		// Currently throws InvalidOperationException via CheckOnLinked.
		// After the fix it must pass through and forward the message.
		var (forward, _) = await manager.ProcessOutMessageAsync(active, token);
		forward.AssertNotNull("Active execution must pass through, not be dropped or throw.");
	}

	#endregion

	#region History+Live Subscription Tests

	/// <summary>
	/// When a second hist+live subscription (From set, To null) arrives for an already-online key,
	/// the subscriber should transition to online after its history finishes.
	/// Currently the subscriber is never added to OnlineSubscribers — this is the bug.
	/// </summary>
	[TestMethod]
	public async Task SecondHistLiveSubscription_ShouldReceiveLiveData_AfterHistoryFinishes()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription — pure live (no From/To), goes online
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Second subscription — hist+live (From set, To null)
		var histLiveMsg = new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 200,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
			From = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
			// To is null — this means "history then live"
		};

		var (toInner2, toOut2) = await manager.ProcessInMessageAsync(histLiveMsg, token);

		// The subscription should be sent to inner with To set (history-only clone)
		toInner2.Length.AssertEqual(1, "Hist+live second subscription should be sent to inner");
		var innerMsg = (MarketDataMessage)toInner2[0];
		innerMsg.To.AssertNotNull("Clone should have To set to make it history-only");

		// Inner adapter responds OK for the hist+live clone
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 200 }, token);

		// Inner adapter sends historical data
		var histData = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc),
			DataTypeEx = DataType.Ticks,
			TradePrice = 100m,
			TradeVolume = 1m,
			OriginalTransactionId = 200,
		};

		var (histForward, _) = await manager.ProcessOutMessageAsync(histData, token);
		histForward.AssertNotNull("Historical data for second subscription should be forwarded");
		// History-phase data of the hist+live child (origId = 200) is this subscriber's
		// private backfill and must carry its own id, not the already-online subscriber's.
		var histIds = ((ISubscriptionIdMessage)histForward).GetSubscriptionIds();
		histIds.Count(id => id == 200).AssertEqual(1, "Historical data must be routed to the hist+live subscriber (200), not the online subscriber (100)");

		// Inner adapter finishes history
		var (finishForward, finishExtra) = await manager.ProcessOutMessageAsync(
			new SubscriptionFinishedMessage { OriginalTransactionId = 200 }, token);

		// After history finishes, the subscriber should receive SubscriptionOnlineMessage
		// (either as forward or extraOut) so it transitions to live
		var allFinishMessages = new List<Message>();
		if (finishForward != null) allFinishMessages.Add(finishForward);
		allFinishMessages.AddRange(finishExtra);

		allFinishMessages.OfType<SubscriptionOnlineMessage>()
			.Count(m => m.OriginalTransactionId == 200)
			.AssertEqual(1, "Second hist+live subscriber should receive SubscriptionOnlineMessage after history finishes");

		// Now verify that live data reaches BOTH subscribers
		var liveData = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 200m,
			TradeVolume = 2m,
		};

		var (liveForward, _) = await manager.ProcessOutMessageAsync(liveData, token);
		liveForward.AssertNotNull("Live data should be forwarded");
		var liveIds = ((ISubscriptionIdMessage)liveForward).GetSubscriptionIds();
		liveIds.Count(id => id == 100).AssertEqual(1, "First subscriber should receive live data");
		liveIds.Count(id => id == 200).AssertEqual(1, "Second (hist+live) subscriber should receive live data after history finished");
	}

	/// <summary>
	/// Same as above but for candle subscriptions — verifies the issue is not candle-specific.
	/// </summary>
	[TestMethod]
	public async Task SecondHistLiveCandleSubscription_ShouldReceiveLiveData()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();
		var candleDataType = TimeSpan.FromMinutes(5).TimeFrame();

		// First subscription — pure live, goes online
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = candleDataType,
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Second subscription — hist+live
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 200,
			SecurityId = secId,
			DataType2 = candleDataType,
			From = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
		}, token);

		// History OK + finish
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 200 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionFinishedMessage { OriginalTransactionId = 200 }, token);

		// Live candle data should reach BOTH subscribers
		var liveCandle = new TimeFrameCandleMessage
		{
			SecurityId = secId,
			TypedArg = TimeSpan.FromMinutes(5),
			OpenTime = logReceiver.CurrentTime,
			OpenPrice = 100m,
			HighPrice = 105m,
			LowPrice = 99m,
			ClosePrice = 102m,
			TotalVolume = 1000m,
			State = CandleStates.Active,
		};

		var (forward, _) = await manager.ProcessOutMessageAsync(liveCandle, token);
		forward.AssertNotNull("Live candle should be forwarded");
		var ids = ((ISubscriptionIdMessage)forward).GetSubscriptionIds();
		ids.Count(id => id == 100).AssertEqual(1, "First subscriber should receive live candle");
		ids.Count(id => id == 200).AssertEqual(1, "Second hist+live subscriber should receive live candle");
	}

	/// <summary>
	/// Verifies that when a hist+live subscription arrives for a key that is still in Active state
	/// (first subscription responded OK but not yet Online), the same bug manifests.
	/// </summary>
	[TestMethod]
	public async Task SecondHistLiveSubscription_WhenFirstActive_ShouldTransitionToOnline()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription — active (response received, but no online yet)
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Level1,
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);

		// Second subscription — hist+live
		var (toInner, _) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 200,
			SecurityId = secId,
			DataType2 = DataType.Level1,
			From = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
		}, token);

		toInner.Length.AssertEqual(1, "Hist+live should be sent to inner");

		// History finishes for second subscription
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 200 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionFinishedMessage { OriginalTransactionId = 200 }, token);

		// First goes online
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Live data should reach BOTH subscribers
		var liveMsg = new Level1ChangeMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
		};
		liveMsg.TryAdd(Level1Fields.LastTradePrice, 50000m);

		var (forward, _) = await manager.ProcessOutMessageAsync(liveMsg, token);
		forward.AssertNotNull("Live data should be forwarded");
		var ids = ((ISubscriptionIdMessage)forward).GetSubscriptionIds();
		ids.Count(id => id == 100).AssertEqual(1, "First subscriber should receive live data");
		ids.Count(id => id == 200).AssertEqual(1, "Second hist+live subscriber should receive live data");
	}

	/// <summary>
	/// Verifies that MarketDepth hist+live second subscription also gets live data.
	/// </summary>
	[TestMethod]
	public async Task SecondHistLiveDepthSubscription_ShouldReceiveLiveData()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription — pure live, goes online
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.MarketDepth,
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Second subscription — hist+live
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 200,
			SecurityId = secId,
			DataType2 = DataType.MarketDepth,
			From = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
		}, token);

		// History finishes
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 200 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionFinishedMessage { OriginalTransactionId = 200 }, token);

		// Live depth data
		var liveDepth = new QuoteChangeMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			Bids = [new QuoteChange(100, 10)],
			Asks = [new QuoteChange(101, 10)],
		};

		var (forward, _) = await manager.ProcessOutMessageAsync(liveDepth, token);
		forward.AssertNotNull("Live depth should be forwarded");
		var ids = ((ISubscriptionIdMessage)forward).GetSubscriptionIds();
		ids.Count(id => id == 100).AssertEqual(1, "First subscriber should receive live depth");
		ids.Count(id => id == 200).AssertEqual(1, "Second hist+live subscriber should receive live depth");
	}

	/// <summary>
	/// Verifies that SubscriptionFinished for a hist+live (HistLive) subscription
	/// is not silently swallowed — the subscriber should be notified.
	/// </summary>
	[TestMethod]
	public async Task HistLiveSubscriptionFinished_ShouldNotBeSwallowed()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription — online
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Second subscription — hist+live
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 200,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
			From = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 200 }, token);

		// When history finishes, the subscriber should get SOME notification
		// (either SubscriptionOnline or SubscriptionFinished-then-Online)
		var (forward, extraOut) = await manager.ProcessOutMessageAsync(
			new SubscriptionFinishedMessage { OriginalTransactionId = 200 }, token);

		var allMessages = new List<Message>();
		if (forward != null) allMessages.Add(forward);
		allMessages.AddRange(extraOut);

		// The subscriber should get either SubscriptionOnlineMessage (promoted to live)
		// or at minimum not have the message completely swallowed
		IsTrue(allMessages.Count > 0,
			"SubscriptionFinished for hist+live subscription should not be silently swallowed — " +
			"subscriber needs notification to transition to live");
	}

	/// <summary>
	/// The mirror of the hist+live child case: here the shared subscription is the one replaying
	/// history and a live-only subscriber joins it. Online means the stream has caught up, so a
	/// subscriber cannot be told it while the stream it joined is still in its history phase; it is
	/// told when the stream is, by the same promotion that serves every other joiner.
	/// </summary>
	[TestMethod]
	public async Task JoinedLiveSubscriber_GoesOnlineOnlyWhenMainHistoryIsDone()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// Main subscription — hist+live (From set, To null): it replays history, then goes live
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
			From = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc),
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		// no SubscriptionOnline yet — the venue is still replaying history

		// Live-only subscriber joins the same key
		var (toInner2, toOut2) = await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 101,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		toInner2.Length.AssertEqual(0, "the joiner reuses the stream that is already open");
		toOut2.OfType<SubscriptionResponseMessage>().Count(m => m.OriginalTransactionId == 101)
			.AssertEqual(1, "its request is acknowledged at once");
		toOut2.OfType<SubscriptionOnlineMessage>().Count(m => m.OriginalTransactionId == 101)
			.AssertEqual(0, "but the stream it joined is still replaying history, so it is not online");

		var (_, extraOut) = await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		extraOut.OfType<SubscriptionOnlineMessage>().Count(m => m.OriginalTransactionId == 101)
			.AssertEqual(1, "history is done and the stream is live, so the joiner is online too");
	}

	/// <summary>
	/// History belongs to whoever asked for it. A subscriber that asked for live data only must not
	/// be handed trades from before it subscribed just because the stream it joined happens to be
	/// replaying them.
	/// </summary>
	[TestMethod]
	public async Task JoinedLiveSubscriber_DoesNotReceiveMainHistory()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
			From = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc),
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);

		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 101,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		// A trade from the main subscription's history phase — years before the joiner asked for anything
		var histTick = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = new DateTime(2023, 1, 2, 12, 0, 0, DateTimeKind.Utc),
			DataTypeEx = DataType.Ticks,
			TradePrice = 100m,
			TradeVolume = 1m,
			OriginalTransactionId = 100,
		};

		var (forward, _) = await manager.ProcessOutMessageAsync(histTick, token);

		forward.AssertNotNull("the subscriber that asked for the history still gets it");

		var ids = ((ISubscriptionIdMessage)forward).GetSubscriptionIds();
		ids.Count(id => id == 100).AssertEqual(1, "history goes to the subscriber that requested it");
		ids.Count(id => id == 101).AssertEqual(0, "a live-only subscriber must not be handed another subscription's backfill");
	}

	/// <summary>
	/// Orders are a shared stream like any other. One that was asked for from a point in time - the way a
	/// connection that opens again asks for everything it had before it closed - replays what is newer to
	/// whoever asked for it. Once that is done the stream is live, and an order goes to everybody on it: to a
	/// subscriber that joined it as well.
	/// </summary>
	[TestMethod]
	[DataRow(false)]
	[DataRow(true)]
	public async Task JoinedSubscriberOfOrders_ReceivesLiveOrders_OnceTheStreamIsLive(bool isMainHistLive)
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		await manager.ProcessInMessageAsync(new OrderStatusMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			From = isMainHistLive ? new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null,
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);

		// somebody else asks for orders too, and is joined to the stream that is already open
		var (toInner, _) = await manager.ProcessInMessageAsync(new OrderStatusMessage { IsSubscribe = true, TransactionId = 101 }, token);

		toInner.Length.AssertEqual(0, "the joiner reuses the stream that is already open");

		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// an order registered now, which the venue reports under the identifier of its registration
		var (forward, _) = await manager.ProcessOutMessageAsync(new ExecutionMessage
		{
			SecurityId = Helper.CreateSecurityId(),
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Transactions,
			OriginalTransactionId = 200,
			TransactionId = 200,
			OrderId = 1,
			OrderState = OrderStates.Active,
			HasOrderInfo = true,
		}, token);

		forward.AssertNotNull("an order passes through");

		var ids = ((ISubscriptionIdMessage)forward).GetSubscriptionIds();

		ids.Count(id => id == 100).AssertEqual(1, "the subscriber that opened the stream gets the order");
		ids.Count(id => id == 101).AssertEqual(1, "a subscriber that joined the stream gets the order once the stream is live");
	}

	#endregion

	#region Subscription Error Routing Tests

	/// <summary>
	/// When a hist+live child subscription (From set, To null) joined onto an already-online key
	/// receives a SubscriptionResponse carrying an Error for its own id, that error must be
	/// forwarded to the hist+live subscriber itself — it explicitly requested the data, so it
	/// has to learn that its history failed.
	///
	/// In the error branch (SubscriptionOnlineManager.cs ~121-133) the child's id is in
	/// info.HistLive, so ChangeState returns false and the method exits via the early
	/// "return (null, [])" — discarding any collected notification. As a result the hist+live
	/// subscriber (200) never receives a SubscriptionResponse with the error. This test asserts
	/// the correct behavior and therefore goes RED on the current engine.
	/// </summary>
	[TestMethod]
	[Timeout(5_000, CooperativeCancellation = true)]
	public async Task HistLiveChildError_ShouldBeForwardedToHistLiveSubscriber()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// First subscription — pure live, goes online.
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Second subscription — hist+live (From set, To null) joined onto the same key.
		// It lands in HistLive and Subscribers, registered by its own id (200).
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 200,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
			From = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
		}, token);

		// Inner adapter reports an error for the hist+live child's history request.
		var (forward, extraOut) = await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage
		{
			OriginalTransactionId = 200,
			Error = new InvalidOperationException("history boom"),
		}, token);

		// The error must reach the hist+live subscriber itself (id 200), not be swallowed.
		var allMessages = new List<Message>();
		if (forward != null) allMessages.Add(forward);
		allMessages.AddRange(extraOut);

		allMessages.OfType<SubscriptionResponseMessage>()
			.Count(m => m.OriginalTransactionId == 200 && m.Error != null)
			.AssertEqual(1, "Hist+live subscriber (200) must be notified of its own subscription error");
	}

	/// <summary>
	/// A hist+live subscription joined onto a key that is already served is still a subscription of
	/// its own to whoever sent it, and its confirmation is theirs to see: above this manager a
	/// subscription counts as started from its confirmation and from nothing else, and one that never
	/// gets it has every row of its history dropped there. The confirmation says nothing of the shared
	/// stream, which stays as it was.
	/// </summary>
	[TestMethod]
	[Timeout(5_000, CooperativeCancellation = true)]
	public async Task HistLiveChildConfirmation_ShouldBeForwardedToHistLiveSubscriber()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 200,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
			From = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
		}, token);

		var (forward, extraOut) = await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 200 }, token);

		var allMessages = new List<Message>();
		if (forward != null) allMessages.Add(forward);
		allMessages.AddRange(extraOut);

		allMessages.OfType<SubscriptionResponseMessage>()
			.Count(m => m.OriginalTransactionId == 200 && m.IsOk())
			.AssertEqual(1, "Hist+live subscriber (200) must be told its own subscription started");

		// The stream it joined is untouched by that: live data still reaches its first subscriber.
		var (liveForward, _) = await manager.ProcessOutMessageAsync(new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 200m,
			TradeVolume = 2m,
		}, token);

		liveForward.AssertNotNull("Live data should be forwarded");
		((ISubscriptionIdMessage)liveForward).GetSubscriptionIds().Count(id => id == 100).AssertEqual(1, "The first subscriber should still receive live data");
	}

	/// <summary>
	/// When a MAIN subscription that has joined subscribers fails, the joined subscribers' ids
	/// must no longer be routable: the whole key dies and each joined subscriber is notified of
	/// the error, so a later data message must not be stamped with a stale joined id.
	///
	/// In the error branch (SubscriptionOnlineManager.cs ~121) only the main's originTransId is
	/// removed from _subscriptionsById; the joined subscribers' ids stay there pointing at the
	/// info that was already removed by key. A subsequent data message carrying the joined id
	/// (200) still resolves via _subscriptionsById and gets forwarded with that id. This test
	/// asserts the correct behavior (no forward / no stale id) and therefore goes RED on the
	/// current engine.
	/// </summary>
	[TestMethod]
	[Timeout(5_000, CooperativeCancellation = true)]
	public async Task MainSubscriptionError_JoinedSubscriberIds_NoLongerRoutable()
	{
		var logReceiver = new TestReceiver();
		var manager = new SubscriptionOnlineManager(logReceiver, _ => true, new SubscriptionOnlineManagerState());
		var token = CancellationToken;

		var secId = Helper.CreateSecurityId();

		// Main subscription — pure live, goes online.
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 100,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage { OriginalTransactionId = 100 }, token);
		await manager.ProcessOutMessageAsync(new SubscriptionOnlineMessage { OriginalTransactionId = 100 }, token);

		// Second subscription (same key, pure live) joins the main one and is registered by id 200.
		await manager.ProcessInMessageAsync(new MarketDataMessage
		{
			IsSubscribe = true,
			TransactionId = 200,
			SecurityId = secId,
			DataType2 = DataType.Ticks,
		}, token);

		// The MAIN subscription (100) fails. The key dies; the joined subscriber (200) is notified.
		await manager.ProcessOutMessageAsync(new SubscriptionResponseMessage
		{
			OriginalTransactionId = 100,
			Error = new InvalidOperationException("main boom"),
		}, token);

		// After the failure, a data message carrying the joined subscriber's stale id (200)
		// must NOT be forwarded — the subscription is gone, so its id must not route anything.
		var data = new ExecutionMessage
		{
			SecurityId = secId,
			ServerTime = logReceiver.CurrentTime,
			DataTypeEx = DataType.Ticks,
			TradePrice = 100m,
			TradeVolume = 10m,
			OriginalTransactionId = 200,
		};

		var (forward, _) = await manager.ProcessOutMessageAsync(data, token);

		// Engine leaks _subscriptionsById[200] -> the message is still forwarded and stamped
		// with the stale id. Correct behavior: nothing is routed for the dead joined id.
		forward.AssertNull("Data for a stale joined id of a failed main subscription must not be routed");
	}

	#endregion
}
