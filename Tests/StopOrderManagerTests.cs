namespace StockSharp.Tests;

[TestClass]
public class StopOrderManagerTests : BaseTestClass
{
	private static SecurityId CreateSecId() => Helper.CreateSecurityId();

	private static StopOrderInfo CreateStopInfo(
		SecurityId secId, Sides side, decimal stopPrice,
		decimal volume = 10, decimal? limitPrice = null,
		bool isTrailing = false, decimal? trailingOffset = null,
		long transactionId = 1, string portfolioName = "test")
	{
		return new()
		{
			TransactionId = transactionId,
			SecurityId = secId,
			Side = side,
			Volume = volume,
			PortfolioName = portfolioName,
			StopPrice = stopPrice,
			LimitPrice = limitPrice,
			IsTrailing = isTrailing,
			TrailingOffset = trailingOffset,
		};
	}

	[TestMethod]
	public void StopMarketBuy_TriggeredWhenPriceRises()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Buy, stopPrice: 105);
		mgr.Register(info);

		// Price below stop - no trigger
		var triggers = mgr.CheckPrice(secId, 100, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);

		// Price at stop - trigger
		triggers = mgr.CheckPrice(secId, 105, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(OrderTypes.Market, triggers[0].ResultingOrder.OrderType);
		Assert.AreEqual(Sides.Buy, triggers[0].ResultingOrder.Side);
		Assert.AreEqual(10m, triggers[0].ResultingOrder.Volume);
	}

	[TestMethod]
	public void StopMarketSell_TriggeredWhenPriceDrops()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Sell, stopPrice: 95);
		mgr.Register(info);

		// Price above stop - no trigger
		var triggers = mgr.CheckPrice(secId, 100, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);

		// Price at stop - trigger
		triggers = mgr.CheckPrice(secId, 95, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(OrderTypes.Market, triggers[0].ResultingOrder.OrderType);
		Assert.AreEqual(Sides.Sell, triggers[0].ResultingOrder.Side);
	}

	[TestMethod]
	public void StopLimitBuy_CreatesLimitOrder()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Buy, stopPrice: 105, limitPrice: 106);
		mgr.Register(info);

		var triggers = mgr.CheckPrice(secId, 106, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(OrderTypes.Limit, triggers[0].ResultingOrder.OrderType);
		Assert.AreEqual(106m, triggers[0].ResultingOrder.Price);
	}

	[TestMethod]
	public void StopLimitSell_CreatesLimitOrder()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Sell, stopPrice: 95, limitPrice: 94);
		mgr.Register(info);

		var triggers = mgr.CheckPrice(secId, 94, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(OrderTypes.Limit, triggers[0].ResultingOrder.OrderType);
		Assert.AreEqual(94m, triggers[0].ResultingOrder.Price);
	}

	[TestMethod]
	public void TrailingStopSell_TracksMaxPrice()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Sell, stopPrice: 95, isTrailing: true, trailingOffset: 5);
		mgr.Register(info);

		// Price rises to 110 - best seen = 110, stop = 105
		var triggers = mgr.CheckPrice(secId, 110, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);

		// Price rises to 115 - best seen = 115, stop = 110
		triggers = mgr.CheckPrice(secId, 115, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);

		// Price drops to 112 - still above 110
		triggers = mgr.CheckPrice(secId, 112, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);

		// Price drops to 110 - triggered (115 - 5 = 110)
		triggers = mgr.CheckPrice(secId, 110, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(OrderTypes.Market, triggers[0].ResultingOrder.OrderType);
		Assert.AreEqual(Sides.Sell, triggers[0].ResultingOrder.Side);
	}

	[TestMethod]
	public void TrailingStopBuy_TracksMinPrice()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Buy, stopPrice: 105, isTrailing: true, trailingOffset: 5);
		mgr.Register(info);

		// Price drops to 90 - best seen = 90, stop = 95
		var triggers = mgr.CheckPrice(secId, 90, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);

		// Price drops to 85 - best seen = 85, stop = 90
		triggers = mgr.CheckPrice(secId, 85, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);

		// Price rises to 88 - still below 90
		triggers = mgr.CheckPrice(secId, 88, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);

		// Price rises to 90 - triggered (85 + 5 = 90)
		triggers = mgr.CheckPrice(secId, 90, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(OrderTypes.Market, triggers[0].ResultingOrder.OrderType);
		Assert.AreEqual(Sides.Buy, triggers[0].ResultingOrder.Side);
	}

	/// <summary>
	/// A trailing stop carries a level before it has seen any price, and that level implies the
	/// watermark it was built from. A first price below that watermark must not become one, or the
	/// stop walks away from the level it was registered at - which is what the same stop reloaded
	/// from storage refuses to do.
	/// </summary>
	[TestMethod]
	public void TrailingStopSell_FirstPriceBelowTheLevelDoesNotMoveIt()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Sell, stopPrice: 95, isTrailing: true, trailingOffset: 5);
		mgr.Register(info);

		var triggers = mgr.CheckPrice(secId, 98, DateTime.UtcNow);

		AreEqual(0, triggers.Count);
		AreEqual(95m, info.StopPrice);
		AreEqual(100m, info.BestSeenPrice);
	}

	/// <summary>
	/// A trailing stop may be registered with an offset and no level at all - the offset is the
	/// trigger. There is no level to imply a watermark, so the first price still becomes one.
	/// </summary>
	[TestMethod]
	public void TrailingStopBuy_WithoutALevelStillTakesTheFirstPrice()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Buy, stopPrice: 0, isTrailing: true, trailingOffset: 5);
		mgr.Register(info);

		var triggers = mgr.CheckPrice(secId, 100, DateTime.UtcNow);

		AreEqual(0, triggers.Count);
		AreEqual(105m, info.StopPrice);
		AreEqual(100m, info.BestSeenPrice);
	}

	/// <summary>
	/// A sell stop trails below its watermark, so a percentage that reaches 100 puts it at zero and
	/// anything beyond puts it below. A buy stop trails above and stays reachable however far.
	/// </summary>
	[TestMethod]
	public void InitialWatermark_IsTheOneTheLevelImplies()
	{
		AreEqual(100m, TrailingStopPriceCalculator.InitialWatermark(95m, 5m, false, Sides.Sell));
		AreEqual(100m, TrailingStopPriceCalculator.InitialWatermark(105m, 5m, false, Sides.Buy));
		AreEqual(100m, TrailingStopPriceCalculator.InitialWatermark(95m, 5m, true, Sides.Sell));

		IsNull(TrailingStopPriceCalculator.InitialWatermark(0m, 5m, false, Sides.Buy),
			"an offset-only stop has no level to imply one, and takes the first price it sees");
	}

	[TestMethod]
	public void PercentOffsetReachability_DependsOnSide()
	{
		IsTrue(TrailingStopPriceCalculator.IsPercentOffsetReachable(5m, Sides.Sell));
		IsFalse(TrailingStopPriceCalculator.IsPercentOffsetReachable(100m, Sides.Sell));
		IsFalse(TrailingStopPriceCalculator.IsPercentOffsetReachable(150m, Sides.Sell));

		IsTrue(TrailingStopPriceCalculator.IsPercentOffsetReachable(5m, Sides.Buy));
		IsTrue(TrailingStopPriceCalculator.IsPercentOffsetReachable(150m, Sides.Buy));

		IsFalse(TrailingStopPriceCalculator.IsPercentOffsetReachable(0m, Sides.Buy));
		IsFalse(TrailingStopPriceCalculator.IsPercentOffsetReachable(-5m, Sides.Sell));
	}

	[TestMethod]
	public void TrailingStopPrice_AbsoluteOffset_RoundTripsBothSides()
	{
		TrailingStopPriceCalculator.CalculateStopPrice(100m, 5m, false, Sides.Sell).AssertEqual(95m);
		TrailingStopPriceCalculator.ReconstructWatermark(95m, 5m, false, Sides.Sell).AssertEqual(100m);

		TrailingStopPriceCalculator.CalculateStopPrice(100m, 5m, false, Sides.Buy).AssertEqual(105m);
		TrailingStopPriceCalculator.ReconstructWatermark(105m, 5m, false, Sides.Buy).AssertEqual(100m);
	}

	[TestMethod]
	public void TrailingStopPrice_PercentOffset_RoundTripsBothSides()
	{
		TrailingStopPriceCalculator.CalculateStopPrice(100m, 5m, true, Sides.Sell).AssertEqual(95m);
		TrailingStopPriceCalculator.ReconstructWatermark(95m, 5m, true, Sides.Sell).AssertEqual(100m);

		TrailingStopPriceCalculator.CalculateStopPrice(100m, 5m, true, Sides.Buy).AssertEqual(105m);
		TrailingStopPriceCalculator.ReconstructWatermark(105m, 5m, true, Sides.Buy).AssertEqual(100m);
	}

	[TestMethod]
	public void TrailingStopPrice_NullOrZeroOffset_KeepsPrice()
	{
		TrailingStopPriceCalculator.CalculateStopPrice(100m, null, false, Sides.Sell).AssertEqual(100m);
		TrailingStopPriceCalculator.ReconstructWatermark(100m, null, false, Sides.Sell).AssertEqual(100m);

		TrailingStopPriceCalculator.CalculateStopPrice(100m, 0m, true, Sides.Buy).AssertEqual(100m);
		TrailingStopPriceCalculator.ReconstructWatermark(100m, 0m, true, Sides.Buy).AssertEqual(100m);
	}

	[TestMethod]
	public void TrailingStopPrice_ZeroPercentFactor_CollapsesStopPrice()
		=> TrailingStopPriceCalculator
			.CalculateStopPrice(125m, 100m, true, Sides.Sell)
			.AssertEqual(0m);

	[TestMethod]
	public void TrailingStopPrice_ZeroPercentFactor_KeepsPersistedStopPrice()
		=> TrailingStopPriceCalculator
			.ReconstructWatermark(25m, 100m, true, Sides.Sell)
			.AssertEqual(25m);

	[TestMethod]
	public void Cancel_RemovesStopOrder()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Buy, stopPrice: 105, transactionId: 42);
		mgr.Register(info);

		var cancelled = mgr.Cancel(42, out var cancelledInfo);
		Assert.IsTrue(cancelled);
		Assert.AreEqual(42L, cancelledInfo.TransactionId);

		// Price reaches stop - should not trigger
		var triggers = mgr.CheckPrice(secId, 110, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);
	}

	[TestMethod]
	public void Cancel_NonExistent_ReturnsFalse()
	{
		var mgr = new StopOrderManager();

		var cancelled = mgr.Cancel(999, out _);
		Assert.IsFalse(cancelled);
	}

	[TestMethod]
	public void MultipleStops_SameSecurity()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();

		mgr.Register(CreateStopInfo(secId, Sides.Buy, stopPrice: 105, transactionId: 1));
		mgr.Register(CreateStopInfo(secId, Sides.Sell, stopPrice: 95, transactionId: 2));
		mgr.Register(CreateStopInfo(secId, Sides.Buy, stopPrice: 110, transactionId: 3));

		// Price = 106: triggers stop buy at 105, not the one at 110
		var triggers = mgr.CheckPrice(secId, 106, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(1L, triggers[0].Info.TransactionId);

		// Price = 110: triggers stop buy at 110
		triggers = mgr.CheckPrice(secId, 110, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(3L, triggers[0].Info.TransactionId);

		// Price = 94: triggers stop sell at 95
		triggers = mgr.CheckPrice(secId, 94, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(2L, triggers[0].Info.TransactionId);
	}

	[TestMethod]
	public void TriggeredStopIsRemoved()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		mgr.Register(CreateStopInfo(secId, Sides.Buy, stopPrice: 105));

		// Trigger
		var triggers = mgr.CheckPrice(secId, 105, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);

		// Check again - should not trigger again
		triggers = mgr.CheckPrice(secId, 110, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);
	}

	[TestMethod]
	public void Clear_RemovesAll()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		mgr.Register(CreateStopInfo(secId, Sides.Buy, stopPrice: 105, transactionId: 1));
		mgr.Register(CreateStopInfo(secId, Sides.Sell, stopPrice: 95, transactionId: 2));

		mgr.Clear();

		var triggers = mgr.CheckPrice(secId, 110, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);
	}

	[TestMethod]
	public void DifferentSecurities_Independent()
	{
		var mgr = new StopOrderManager();
		var secId1 = CreateSecId();
		var secId2 = CreateSecId();

		mgr.Register(CreateStopInfo(secId1, Sides.Buy, stopPrice: 105, transactionId: 1));
		mgr.Register(CreateStopInfo(secId2, Sides.Buy, stopPrice: 200, transactionId: 2));

		// Only secId1 should trigger
		var triggers = mgr.CheckPrice(secId1, 110, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(1L, triggers[0].Info.TransactionId);

		// secId2 still pending
		triggers = mgr.CheckPrice(secId2, 150, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);
	}

	[TestMethod]
	public void GetStopIds_ListsWhatRestsOnThatSecurityOnly()
	{
		var mgr = new StopOrderManager();
		var secId1 = CreateSecId();
		var secId2 = CreateSecId();

		mgr.Register(CreateStopInfo(secId1, Sides.Buy, stopPrice: 105, transactionId: 1));
		mgr.Register(CreateStopInfo(secId1, Sides.Sell, stopPrice: 95, transactionId: 2));
		mgr.Register(CreateStopInfo(secId2, Sides.Buy, stopPrice: 200, transactionId: 3));

		AreEquivalent(new[] { 1L, 2L }, mgr.GetStopIds(secId1).ToArray(), "both stops on the first security");
		AreEquivalent(new[] { 3L }, mgr.GetStopIds(secId2).ToArray(), "and only its own on the second");
		HasCount(0, mgr.GetStopIds(CreateSecId()).ToArray(), "a security nothing rests on has nothing to list");
	}

	[TestMethod]
	public void GetStopIds_ForgetsWhatWasCancelledOrTriggered()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();

		mgr.Register(CreateStopInfo(secId, Sides.Buy, stopPrice: 105, transactionId: 1));
		mgr.Register(CreateStopInfo(secId, Sides.Buy, stopPrice: 110, transactionId: 2));
		mgr.Register(CreateStopInfo(secId, Sides.Sell, stopPrice: 95, transactionId: 3));

		IsTrue(mgr.Cancel(1, out _), "the first stop is cancelled");
		AreEqual(1, mgr.CheckPrice(secId, 110, DateTime.UtcNow).Count, "and the second one fires");

		AreEquivalent(new[] { 3L }, mgr.GetStopIds(secId).ToArray(), "only the stop that is still waiting is listed");

		mgr.Clear();
		HasCount(0, mgr.GetStopIds(secId).ToArray(), "and a cleared manager holds nothing at all");
	}

	[TestMethod]
	public void GetStopIds_FollowsAReplaceOntoItsSecurity()
	{
		var mgr = new StopOrderManager();
		var from = CreateSecId();
		var to = CreateSecId();

		mgr.Register(CreateStopInfo(from, Sides.Buy, stopPrice: 105, transactionId: 1));
		IsTrue(mgr.Replace(1, CreateStopInfo(to, Sides.Buy, stopPrice: 105, transactionId: 2)), "the stop is replaced onto another security");

		HasCount(0, mgr.GetStopIds(from).ToArray(), "nothing rests on the security it left");
		AreEquivalent(new[] { 2L }, mgr.GetStopIds(to).ToArray(), "and the replacement rests on the one it names");
	}

	[TestMethod]
	public void ResultingOrder_HasCorrectFields()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Buy, stopPrice: 105, volume: 50, portfolioName: "myPortfolio");
		mgr.Register(info);

		var triggers = mgr.CheckPrice(secId, 105, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);

		var order = triggers[0].ResultingOrder;
		Assert.AreEqual(secId, order.SecurityId);
		Assert.AreEqual(Sides.Buy, order.Side);
		Assert.AreEqual(50m, order.Volume);
		Assert.AreEqual("myPortfolio", order.PortfolioName);
		Assert.AreEqual(OrderTypes.Market, order.OrderType);
	}

	[TestMethod]
	public void Replace_UpdatesStopPrice()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		mgr.Register(CreateStopInfo(secId, Sides.Sell, stopPrice: 95, transactionId: 1));

		// Replace with new stop price
		var replaced = mgr.Replace(1, CreateStopInfo(secId, Sides.Sell, stopPrice: 90, transactionId: 2));
		Assert.IsTrue(replaced);

		// Old price should not trigger
		var triggers = mgr.CheckPrice(secId, 95, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);

		// New price should trigger
		triggers = mgr.CheckPrice(secId, 90, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(2L, triggers[0].Info.TransactionId);
	}

	[TestMethod]
	public void Replace_NonExistent_ReturnsFalse()
	{
		var mgr = new StopOrderManager();

		var replaced = mgr.Replace(999, CreateStopInfo(CreateSecId(), Sides.Buy, stopPrice: 100, transactionId: 2));
		Assert.IsFalse(replaced);
	}

	[TestMethod]
	public void Replace_ChangesFromBuyToSell()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		mgr.Register(CreateStopInfo(secId, Sides.Buy, stopPrice: 105, volume: 10, transactionId: 1));

		// Replace buy stop with sell stop
		var replaced = mgr.Replace(1, CreateStopInfo(secId, Sides.Sell, stopPrice: 90, volume: 20, transactionId: 2));
		Assert.IsTrue(replaced);

		// Buy trigger should not work
		var triggers = mgr.CheckPrice(secId, 110, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);

		// Sell trigger at new price
		triggers = mgr.CheckPrice(secId, 89, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(Sides.Sell, triggers[0].ResultingOrder.Side);
		Assert.AreEqual(20m, triggers[0].ResultingOrder.Volume);
	}

	[TestMethod]
	public void StopOrderCondition_PropertiesRoundTrip()
	{
		var cond = new StopOrderCondition
		{
			ActivationPrice = 105.5m,
			ClosePositionPrice = 106m,
			IsTrailing = true,
			TrailingOffset = 3.5m,
		};

		Assert.AreEqual(105.5m, cond.ActivationPrice);
		Assert.AreEqual(106m, cond.ClosePositionPrice);
		Assert.IsTrue(cond.IsTrailing);
		Assert.AreEqual(3.5m, cond.TrailingOffset);
	}

	[TestMethod]
	public void TakeProfitSell_TriggeredWhenPriceRises()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Sell, stopPrice: 110);
		info.InvertTrigger = true;
		mgr.Register(info);

		// Price below target — should NOT trigger (TakeProfit sell waits for price to rise)
		var triggers = mgr.CheckPrice(secId, 105, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);

		// Price at target — trigger
		triggers = mgr.CheckPrice(secId, 110, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(Sides.Sell, triggers[0].ResultingOrder.Side);
	}

	[TestMethod]
	public void TakeProfitBuy_TriggeredWhenPriceDrops()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Buy, stopPrice: 90);
		info.InvertTrigger = true;
		mgr.Register(info);

		// Price above target — should NOT trigger (TakeProfit buy waits for price to drop)
		var triggers = mgr.CheckPrice(secId, 95, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);

		// Price at target — trigger
		triggers = mgr.CheckPrice(secId, 90, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(Sides.Buy, triggers[0].ResultingOrder.Side);
	}

	[TestMethod]
	public void TakeProfitSell_NotTriggeredByPriceDrop()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Sell, stopPrice: 110);
		info.InvertTrigger = true;
		mgr.Register(info);

		// Without InvertTrigger, Sell would trigger when price <= 110.
		// With InvertTrigger, Sell should only trigger when price >= 110.
		// Price drops well below — must NOT trigger.
		var triggers = mgr.CheckPrice(secId, 80, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count, "TakeProfit Sell must NOT trigger on price drop");
	}

	[TestMethod]
	public void TakeProfitBuy_NotTriggeredByPriceRise()
	{
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Buy, stopPrice: 90);
		info.InvertTrigger = true;
		mgr.Register(info);

		// Without InvertTrigger, Buy would trigger when price >= 90.
		// With InvertTrigger, Buy should only trigger when price <= 90.
		// Price rises well above — must NOT trigger.
		var triggers = mgr.CheckPrice(secId, 120, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count, "TakeProfit Buy must NOT trigger on price rise");
	}

	[TestMethod]
	public void StopLimitBuy_PercentLimit_ResolvedAtTrigger()
	{
		// IsLimitPricePercent=true: LimitPrice (2) is 2% slippage above the absolute stop price.
		// For Buy stop at 100: resulting limit order price = 100 * (1 + 2/100) = 102.
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Buy, stopPrice: 100, limitPrice: 2);
		info.IsLimitPricePercent = true;
		mgr.Register(info);

		var triggers = mgr.CheckPrice(secId, 100, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(OrderTypes.Limit, triggers[0].ResultingOrder.OrderType);
		Assert.AreEqual(102m, triggers[0].ResultingOrder.Price, "Buy stop percent limit must resolve to stop*(1+pct/100)");
	}

	[TestMethod]
	public void StopLimitSell_PercentLimit_ResolvedAtTrigger()
	{
		// For Sell stop at 100 with 2% slippage tolerance: limit = 100 * (1 - 2/100) = 98.
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Sell, stopPrice: 100, limitPrice: 2);
		info.IsLimitPricePercent = true;
		mgr.Register(info);

		var triggers = mgr.CheckPrice(secId, 100, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
		Assert.AreEqual(OrderTypes.Limit, triggers[0].ResultingOrder.OrderType);
		Assert.AreEqual(98m, triggers[0].ResultingOrder.Price, "Sell stop percent limit must resolve to stop*(1-pct/100)");
	}

	[TestMethod]
	public void TrailingSell_PercentOffset_StopFollowsWatermark()
	{
		// Sell trailing with 5% offset: as market rises, stop = high*(1-5/100).
		// BestSeen=120 → StopPrice=120*0.95=114. Price falls to 114 → trigger.
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Sell, stopPrice: 100, isTrailing: true, trailingOffset: 5);
		info.IsTrailingOffsetPercent = true;
		mgr.Register(info);

		// Price rises — no trigger, stop recomputed from high watermark
		var triggers = mgr.CheckPrice(secId, 120, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);
		Assert.AreEqual(114m, info.StopPrice, "Trailing sell percent: stop must track high*(1-pct/100)");

		// Price falls to the new stop — trigger
		triggers = mgr.CheckPrice(secId, 114, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
	}

	[TestMethod]
	public void TrailingBuy_PercentOffset_StopFollowsWatermark()
	{
		// Buy trailing with 5% offset: as market falls, stop = low*(1+5/100).
		// BestSeen=80 → StopPrice=80*1.05=84. Price rises to 84 → trigger.
		var mgr = new StopOrderManager();
		var secId = CreateSecId();
		var info = CreateStopInfo(secId, Sides.Buy, stopPrice: 100, isTrailing: true, trailingOffset: 5);
		info.IsTrailingOffsetPercent = true;
		mgr.Register(info);

		var triggers = mgr.CheckPrice(secId, 80, DateTime.UtcNow);
		Assert.AreEqual(0, triggers.Count);
		Assert.AreEqual(84m, info.StopPrice, "Trailing buy percent: stop must track low*(1+pct/100)");

		triggers = mgr.CheckPrice(secId, 84, DateTime.UtcNow);
		Assert.AreEqual(1, triggers.Count);
	}

	/// <summary>
	/// Registers a conditional order through the engine's own registration path, the way a client order
	/// arrives, so the condition is translated by the engine rather than by the test.
	/// </summary>
	private static MatchingEngineAdapter RegisterStop(SecurityId secId, Sides side, OrderCondition condition)
	{
		var engine = new MatchingEngineAdapter();

		engine.ProcessOrderRegister(new()
		{
			TransactionId = 1,
			SecurityId = secId,
			PortfolioName = "test",
			Side = side,
			OrderType = OrderTypes.Conditional,
			Volume = 10,
			LocalTime = DateTime.UtcNow,
			Condition = condition,
		}, []);

		return engine;
	}

	[TestMethod]
	public void RegisteredPercentClosePrice_ResolvedAgainstActivationPrice()
	{
		// A percent close price registered on the condition must still be a percent once the stop fires.
		// ClosePositionPrice is a percent of the activation price, and a buy stop pays up:
		// 100 * (1 + 2/100) = 102.
		var secId = CreateSecId();

		var engine = RegisterStop(secId, Sides.Buy, new StopOrderCondition()
		{
			ActivationPrice = 100m,
			ClosePositionPrice = 2m,
			IsClosePositionPricePercent = true,
		});

		var triggers = engine.StopOrderManager.CheckPrice(secId, 100m, DateTime.UtcNow);

		AreEqual(1, triggers.Count, "a buy stop at 100 must fire when the market reaches 100");
		AreEqual<OrderTypes?>(OrderTypes.Limit, triggers[0].ResultingOrder.OrderType, "a stop naming a close price places a limit order");
		AreEqual(102m, triggers[0].ResultingOrder.Price, "a 2 percent close price on a buy stop at 100 is 102, not 2");
	}

	[TestMethod]
	[DataRow(Sides.Sell)]
	[DataRow(Sides.Buy)]
	public void TrailingStopWithoutInitialLevelReportsTheFirstMarketLevel(Sides side)
	{
		var id = CreateSecId();
		var now = DateTime.UtcNow;
		var engine = new MatchingEngineAdapter();
		var messages = new List<Message>();
		engine.ProcessOrderRegister(new()
		{
			TransactionId = 1,
			SecurityId = id,
			PortfolioName = "test",
			Side = side,
			OrderType = OrderTypes.Conditional,
			Volume = 1m,
			LocalTime = now,
			Condition = new StopOrderCondition { IsTrailing = true, TrailingOffset = 5m },
		}, messages);

		var accepted = messages.OfType<ExecutionMessage>().Single();
		AreEqual(OrderStates.Active, accepted.OrderState);
		IsNull(((IStopLossOrderCondition)accepted.Condition).ActivationPrice);

		messages.Clear();
		engine.CheckStopOrders(id, 107m, now.AddSeconds(1), messages);
		engine.CheckStopOrders(id, 107m, now.AddSeconds(2), messages);
		var moved = messages.OfType<ExecutionMessage>().Single();
		AreEqual(accepted.OrderId, moved.OrderId);
		AreEqual(side == Sides.Sell ? 102m : 112m, ((IStopLossOrderCondition)moved.Condition).ActivationPrice);
		IsNull(((IStopLossOrderCondition)accepted.Condition).ActivationPrice);
	}

	[TestMethod]
	public void TrailingStopPublishesOnlyNewLevelsWithStableOrderIdentity()
	{
		var id = CreateSecId();
		var condition = new StopOrderCondition { ActivationPrice = 95m, IsTrailing = true, TrailingOffset = 5m };
		var engine = RegisterStop(id, Sides.Sell, condition);
		var now = DateTime.UtcNow;
		var messages = new List<Message>();

		engine.CheckStopOrders(id, 107m, now, messages);
		engine.CheckStopOrders(id, 106m, now.AddSeconds(1), messages);
		engine.CheckStopOrders(id, 108m, now.AddSeconds(2), messages);

		var updates = messages.OfType<ExecutionMessage>().ToArray();
		AreEqual(2, updates.Length);
		AreEqual(1L, updates[0].OriginalTransactionId);
		IsTrue(updates[0].OrderId.HasValue);
		AreEqual(updates[0].OrderId, updates[1].OrderId);
		AreEqual(OrderStates.Active, updates[1].OrderState);
		AreEqual(102m, ((IStopLossOrderCondition)updates[0].Condition).ActivationPrice);
		AreEqual(103m, ((IStopLossOrderCondition)updates[1].Condition).ActivationPrice);
		AreEqual(95m, condition.ActivationPrice);
	}

	[TestMethod]
	public void RegisteredPercentTrailingOffset_TrailsByPercentOfWatermark()
	{
		// A percent trailing offset registered on the condition must still be a percent once the stop
		// trails. A sell trailing 5 percent below a high of 120 rests at 120 * (1 - 5/100) = 114,
		// so 114.9 is still above it and must not fire.
		var secId = CreateSecId();

		var engine = RegisterStop(secId, Sides.Sell, new StopOrderCondition()
		{
			ActivationPrice = 100m,
			IsTrailing = true,
			TrailingOffset = 5m,
			IsTrailingOffsetPercent = true,
		});

		var mgr = engine.StopOrderManager;

		AreEqual(0, mgr.CheckPrice(secId, 120m, DateTime.UtcNow).Count, "a rising market moves a trailing sell up, it does not fire it");
		AreEqual(0, mgr.CheckPrice(secId, 114.9m, DateTime.UtcNow).Count, "114.9 has not reached a stop trailing 5 percent below 120");

		var triggers = mgr.CheckPrice(secId, 114m, DateTime.UtcNow);

		AreEqual(1, triggers.Count, "the market reached the trailed stop");
		AreEqual(114m, triggers[0].Info.StopPrice, "a 5 percent trail below a high of 120 rests at 114");
	}

	[TestMethod]
	public void RegisteredTakeProfitSell_FiresWhenTheMarketRisesToIt()
	{
		// A condition that names a take-profit price and no stop-loss price is a take-profit: a sell
		// take at 110 waits while the market is below it and fires when it reaches 110. Read as a
		// stop-loss it carries no activation price at all, rests at 0 and can never fire.
		var secId = CreateSecId();

		var condition = new EmulationOrderCondition();
		((ITakeProfitOrderCondition)condition).ActivationPrice = 110m;

		var mgr = RegisterStop(secId, Sides.Sell, condition).StopOrderManager;

		AreEqual(0, mgr.CheckPrice(secId, 105m, DateTime.UtcNow).Count, "105 has not reached a take-profit asking for 110");

		var triggers = mgr.CheckPrice(secId, 110m, DateTime.UtcNow);

		AreEqual(1, triggers.Count, "a sell take-profit at 110 must fire when the market reaches 110");
		AreEqual(110m, triggers[0].Info.StopPrice, "and fire at the price it named, not at 0");
	}

	[TestMethod]
	public void RegisteredTakeProfitBuy_DoesNotFireBeforeTheMarketFallsToIt()
	{
		// The other side of the same rule: a buy take-profit at 90 waits for the market to fall to 90.
		// Read as a stop-loss with no activation price it sits at 0, which every price is above, so it
		// fires on the first quote it sees and buys the market it was meant to wait out.
		var secId = CreateSecId();

		var condition = new EmulationOrderCondition();
		((ITakeProfitOrderCondition)condition).ActivationPrice = 90m;

		var mgr = RegisterStop(secId, Sides.Buy, condition).StopOrderManager;

		AreEqual(0, mgr.CheckPrice(secId, 100m, DateTime.UtcNow).Count, "100 is above a buy take-profit waiting for 90, so nothing may fire");

		var triggers = mgr.CheckPrice(secId, 90m, DateTime.UtcNow);

		AreEqual(1, triggers.Count, "a buy take-profit at 90 must fire when the market falls to 90");
		AreEqual(90m, triggers[0].Info.StopPrice, "and fire at the price it named, not at 0");
	}
}
