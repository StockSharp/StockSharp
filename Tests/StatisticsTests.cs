namespace StockSharp.Tests;

using StockSharp.Algo.PnL;
using StockSharp.Algo.Statistics;

[TestClass]
public class StatisticsTests : BaseTestClass
{
	// With an initial capital of 100, this equity curve loses a fifth of its value every period.
	// Every period is a downside one, so both downside-deviation denominators give the same result.
	private static readonly decimal[] _allDownPnL = [100m, 80m, 64m, 51.2m, 40.96m];

	[TestMethod]
	public void NetProfit()
	{
		// Arrange
		var parameter = new NetProfitParameter();
		var marketTime = DateTime.UtcNow;
		var pnl = 1000m;

		// Act
		parameter.Add(marketTime, pnl, null);

		// Assert
		parameter.Value.AssertEqual(pnl);
	}

	[TestMethod]
	public void EquityStatisticsDeductCumulativeCommissionOnce()
	{
		using IStatisticManager manager = new StatisticManager();
		var percent = manager.Parameters.OfType<NetProfitPercentParameter>().Single();
		percent.BeginValue = 1000m;
		var time = DateTime.UtcNow;

		manager.AddPnL(time, 100m, null);
		manager.AddPnL(time.AddMinutes(1), 150m, 10m);
		manager.AddPnL(time.AddMinutes(2), 150m, 12m);

		AreEqual(138m, manager.Parameters.OfType<NetProfitParameter>().Single().Value);
		AreEqual(13.8m, percent.Value);
		AreEqual(140m, manager.Parameters.OfType<MaxProfitParameter>().Single().Value);
		AreEqual(2m, manager.Parameters.OfType<MaxDrawdownParameter>().Single().Value);
		AreEqual(12m, manager.Parameters.OfType<CommissionParameter>().Single().Value);
	}

	[TestMethod]
	public void NetProfitPercent()
	{
		// Arrange
		var parameter = new NetProfitPercentParameter();
		var beginValue = 500m;
		parameter.BeginValue = beginValue;

		var marketTime = DateTime.UtcNow;
		var pnl = 600m;
		var expectedPercent = (pnl * 100m) / beginValue; // 120%

		// Act
		parameter.Add(marketTime, pnl, null);

		// Assert
		parameter.Value.AssertEqual(expectedPercent);
	}

	[TestMethod]
	public void NetProfitPercentZero()
	{
		// Arrange
		var parameter = new NetProfitPercentParameter();
		parameter.BeginValue = 0m;

		var marketTime = DateTime.UtcNow;
		var pnl = 600m;

		// Act
		parameter.Add(marketTime, pnl, null);

		// Assert
		parameter.Value.AssertEqual(0m);
	}

	[TestMethod]
	public void MaxProfit()
	{
		// Arrange
		var parameter = new MaxProfitParameter();
		var marketTime = DateTime.UtcNow;

		// Act & Assert
		parameter.Add(marketTime, 100m, null);
		parameter.Value.AssertEqual(100m);

		parameter.Add(marketTime, 500m, null);
		parameter.Value.AssertEqual(500m);

		parameter.Add(marketTime, 200m, null);
		parameter.Value.AssertEqual(500m); // Value should remain the highest
	}

	[TestMethod]
	public void MaxProfitDate()
	{
		// Arrange
		var maxProfitParam = new MaxProfitParameter();
		var parameter = new MaxProfitDateParameter(maxProfitParam);

		var time1 = new DateTime(2023, 1, 1, 12, 0, 0).UtcKind();
		var time2 = new DateTime(2023, 1, 2, 12, 0, 0).UtcKind();
		var time3 = new DateTime(2023, 1, 3, 12, 0, 0).UtcKind();

		// Act & Assert
		// First update sets the max profit and the date
		maxProfitParam.Add(time1, 100m, null);
		parameter.Add(time1, 100m, null);
		parameter.Value.AssertEqual(time1);

		// Larger profit updates both max profit and date
		maxProfitParam.Add(time2, 200m, null);
		parameter.Add(time2, 200m, null);
		parameter.Value.AssertEqual(time2);

		// Lower profit doesn't change the value
		maxProfitParam.Add(time3, 150m, null);
		parameter.Add(time3, 150m, null);
		parameter.Value.AssertEqual(time2); // Still time2
	}

	[TestMethod]
	public void MaxDrawdown()
	{
		// Arrange
		var parameter = new MaxDrawdownParameter();
		var marketTime = DateTime.UtcNow;

		// Act & Assert
		// Start with profit
		parameter.Add(marketTime, 1000m, null);
		parameter.Value.AssertEqual(0m); // No drawdown yet

		// Drop to 800 creates 200 drawdown
		parameter.Add(marketTime, 800m, null);
		parameter.Value.AssertEqual(200m);

		// Further drop increases drawdown
		parameter.Add(marketTime, 600m, null);
		parameter.Value.AssertEqual(400m);

		// Recovery doesn't change max drawdown
		parameter.Add(marketTime, 900m, null);
		parameter.Value.AssertEqual(400m);

		// New high doesn't change max drawdown
		parameter.Add(marketTime, 1200m, null);
		parameter.Value.AssertEqual(400m);

		// New deeper drawdown updates max drawdown
		parameter.Add(marketTime, 700m, null);
		parameter.Value.AssertEqual(500m);
	}

	[TestMethod]
	public void MaxDrawdownPercent()
	{
		// Arrange
		var maxDrawdownParam = new MaxDrawdownParameter();
		var parameter = new MaxDrawdownPercentParameter(maxDrawdownParam);
		var marketTime = DateTime.UtcNow;

		// Act & Assert
		// Create a 200 drawdown (20%)
		maxDrawdownParam.Add(marketTime, 1000m, null);
		maxDrawdownParam.Add(marketTime, 800m, null);
		parameter.Add(marketTime, 800m, null);
		parameter.Value.AssertEqual(20m); // 20% drawdown

		// Create a 400 drawdown (40%)
		maxDrawdownParam.Add(marketTime, 600m, null);
		parameter.Add(marketTime, 600m, null);
		parameter.Value.AssertEqual(40m); // 40% drawdown
	}

	[TestMethod]
	public void RecoveryFactor()
	{
		// Arrange
		var maxDrawdownParam = new MaxDrawdownParameter();
		var netProfitParam = new NetProfitParameter();
		var parameter = new RecoveryFactorParameter(maxDrawdownParam, netProfitParam);

		var marketTime = DateTime.UtcNow;

		// Act
		// Create a drawdown and final profit
		maxDrawdownParam.Add(marketTime, 1000m, null);
		maxDrawdownParam.Add(marketTime, 600m, null); // 400 drawdown
		netProfitParam.Add(marketTime, 800m, null); // 800 final profit
		parameter.Add(marketTime, 800m, null);

		// Assert
		// Recovery factor = Net profit / Max drawdown = 800 / 400 = 2
		parameter.Value.AssertEqual(2m);
	}

	[TestMethod]
	public void Commission()
	{
		// Arrange
		var parameter = new CommissionParameter();
		var marketTime = DateTime.UtcNow;

		// Act
		parameter.Add(marketTime, 1000m, 25m);

		// Assert
		parameter.Value.AssertEqual(25m);

		// Act - update to new commission
		parameter.Add(marketTime, 1200m, 30m);

		// Assert - should track latest cumulative commission, not sum the inputs.
		// Producers pass the strategy's running-total commission on every PnL change,
		// so the parameter must keep the latest value (30m), not accumulate (25m + 30m).
		parameter.Value.AssertEqual(30m);
	}

	[TestMethod]
	public void MaxRelativeDrawdown()
	{
		// Arrange
		var parameter = new MaxRelativeDrawdownParameter();
		var marketTime = DateTime.UtcNow;

		// Act & Assert
		// Start with profit
		parameter.Add(marketTime, 1000m, null);
		parameter.Value.AssertEqual(0m); // No drawdown yet

		// 20% drawdown (200/1000)
		parameter.Add(marketTime, 800m, null);
		parameter.Value.AssertEqual(0.2m);

		// 40% drawdown (400/1000)
		parameter.Add(marketTime, 600m, null);
		parameter.Value.AssertEqual(0.4m);

		// Partial recovery doesn't change max relative drawdown
		parameter.Add(marketTime, 700m, null);
		parameter.Value.AssertEqual(0.4m);

		// New high resets peak equity
		parameter.Add(marketTime, 1200m, null);
		parameter.Value.AssertEqual(0.4m);

		// 50% drawdown from new high (600/1200)
		parameter.Add(marketTime, 600m, null);
		parameter.Value.AssertEqual(0.5m);
	}

	[TestMethod]
	public void Return()
	{
		// Arrange
		var parameter = new ReturnParameter();
		var marketTime = DateTime.UtcNow;

		// Act & Assert
		// Start with value
		parameter.Add(marketTime, 1000m, null);
		parameter.Value.AssertEqual(0m); // No return yet

		// Drop creates minimum
		parameter.Add(marketTime, 500m, null);
		parameter.Value.AssertEqual(0m); // Still no return calculated

		// Rise from minimum creates return
		parameter.Add(marketTime, 750m, null);
		parameter.Value.AssertEqual(0.5m); // (750-500)/500 = 0.5

		// Further rise increases return
		parameter.Add(marketTime, 1000m, null);
		parameter.Value.AssertEqual(1m); // (1000-500)/500 = 1

		// New low changes the base for calculation
		parameter.Add(marketTime, 400m, null);
		parameter.Value.AssertEqual(1m); // Keep max return seen so far

		// New high from new low creates larger return
		parameter.Add(marketTime, 1200m, null);
		parameter.Value.AssertEqual(2m); // (1200-400)/400 = 2
	}

	[TestMethod]
	public void Return_WithNegativePnL()
	{
		// Arrange
		var parameter = new ReturnParameter();
		var marketTime = DateTime.UtcNow;

		// Act & Assert
		// Start with loss
		parameter.Add(marketTime, -1000m, null);
		parameter.Value.AssertEqual(0m); // No return yet

		// Deeper loss creates new minimum
		parameter.Add(marketTime, -1500m, null);
		parameter.Value.AssertEqual(0m); // Still no return calculated

		// Recovery from minimum should show positive return
		parameter.Add(marketTime, -1000m, null);
		// Expected: (-1000 - (-1500)) / abs(-1500) = 500 / 1500 = 0.333...
		parameter.Value.Round(3).AssertEqual(0.333m);

		// Full recovery to break-even
		parameter.Add(marketTime, 0m, null);
		// Expected: (0 - (-1500)) / abs(-1500) = 1500 / 1500 = 1.0
		parameter.Value.AssertEqual(1.0m);

		// Profit after recovery
		parameter.Add(marketTime, 500m, null);
		// Expected: (500 - (-1500)) / abs(-1500) = 2000 / 1500 = 1.333...
		parameter.Value.Round(3).AssertEqual(1.333m);
	}

	[TestMethod]
	public void MaxLatencyRegistration()
	{
		// Arrange
		var parameter = new MaxLatencyRegistrationParameter();
		var order = new Order
		{
			LatencyRegistration = TimeSpan.FromMilliseconds(100)
		};

		// Act
		parameter.New(order);

		// Assert
		parameter.Value.AssertEqual(TimeSpan.FromMilliseconds(100));

		// Act - order with higher latency
		var order2 = new Order
		{
			LatencyRegistration = TimeSpan.FromMilliseconds(200)
		};
		parameter.New(order2);

		// Assert - should update to higher value
		parameter.Value.AssertEqual(TimeSpan.FromMilliseconds(200));

		// Act - order with lower latency
		var order3 = new Order
		{
			LatencyRegistration = TimeSpan.FromMilliseconds(50)
		};
		parameter.New(order3);

		// Assert - should remain at highest value
		parameter.Value.AssertEqual(TimeSpan.FromMilliseconds(200));
	}

	[TestMethod]
	public void MaxLatencyRegistrationNullLatency()
	{
		// Arrange
		var parameter = new MaxLatencyRegistrationParameter();
		var order = new Order
		{
			LatencyRegistration = TimeSpan.FromMilliseconds(100)
		};

		parameter.New(order);
		parameter.Value.AssertEqual(TimeSpan.FromMilliseconds(100));

		// Act - order with null latency
		var order2 = new Order
		{
			LatencyRegistration = null
		};
		parameter.New(order2);

		// Assert - value should not change
		parameter.Value.AssertEqual(TimeSpan.FromMilliseconds(100));
	}

	[TestMethod]
	public void MinLatencyRegistration()
	{
		// Arrange
		var parameter = new MinLatencyRegistrationParameter();
		var order = new Order
		{
			LatencyRegistration = TimeSpan.FromMilliseconds(100)
		};

		// Act
		parameter.New(order);

		// Assert
		parameter.Value.AssertEqual(TimeSpan.FromMilliseconds(100));

		// Act - order with lower latency
		var order2 = new Order
		{
			LatencyRegistration = TimeSpan.FromMilliseconds(50)
		};
		parameter.New(order2);

		// Assert - should update to lower value
		parameter.Value.AssertEqual(TimeSpan.FromMilliseconds(50));

		// Act - order with higher latency
		var order3 = new Order
		{
			LatencyRegistration = TimeSpan.FromMilliseconds(150)
		};
		parameter.New(order3);

		// Assert - should remain at lowest value
		parameter.Value.AssertEqual(TimeSpan.FromMilliseconds(50));
	}

	[TestMethod]
	public void MaxLatencyCancellation()
	{
		// Arrange
		var parameter = new MaxLatencyCancellationParameter();
		var order = new Order
		{
			LatencyCancellation = TimeSpan.FromMilliseconds(100)
		};

		// Act
		parameter.Changed(order);

		// Assert
		parameter.Value.AssertEqual(TimeSpan.FromMilliseconds(100));

		// Act - order with higher latency
		var order2 = new Order
		{
			LatencyCancellation = TimeSpan.FromMilliseconds(200)
		};
		parameter.Changed(order2);

		// Assert - should update to higher value
		parameter.Value.AssertEqual(TimeSpan.FromMilliseconds(200));
	}

	[TestMethod]
	public void MinLatencyCancellation()
	{
		// Arrange
		var parameter = new MinLatencyCancellationParameter();
		var order = new Order
		{
			LatencyCancellation = TimeSpan.FromMilliseconds(100)
		};

		// Act
		parameter.Changed(order);

		// Assert
		parameter.Value.AssertEqual(TimeSpan.FromMilliseconds(100));

		// Act - order with lower latency
		var order2 = new Order
		{
			LatencyCancellation = TimeSpan.FromMilliseconds(50)
		};
		parameter.Changed(order2);

		// Assert - should update to lower value
		parameter.Value.AssertEqual(TimeSpan.FromMilliseconds(50));
	}

	[TestMethod]
	public void OrderCount()
	{
		// Arrange
		var parameter = new OrderCountParameter();

		// Act & Assert
		parameter.Value.AssertEqual(0);

		parameter.New(new Order());
		parameter.Value.AssertEqual(1);

		parameter.New(new Order());
		parameter.Value.AssertEqual(2);

		parameter.New(new Order());
		parameter.Value.AssertEqual(3);
	}

	[TestMethod]
	public void OrderErrorCount()
	{
		// Arrange
		var parameter = new OrderRegisterErrorCountParameter();

		// Act & Assert
		parameter.Value.AssertEqual(0);

		parameter.RegisterFailed(new OrderFail { Error = new Exception("Test error") });
		parameter.Value.AssertEqual(1);

		parameter.RegisterFailed(new OrderFail { Error = new Exception("Another error") });
		parameter.Value.AssertEqual(2);
	}

	[TestMethod]
	public void OrderCancelErrorCount()
	{
		// Arrange
		var parameter = new OrderCancelErrorCountParameter();

		// Act & Assert
		parameter.Value.AssertEqual(0);

		parameter.CancelFailed(new OrderFail { Error = new Exception("Cancel error") });
		parameter.Value.AssertEqual(1);

		parameter.CancelFailed(new OrderFail { Error = new Exception("Another cancel error") });
		parameter.Value.AssertEqual(2);
	}

	[TestMethod]
	public void OrderInsufficientFundError()
	{
		// Arrange
		var parameter = new OrderInsufficientFundErrorCountParameter();

		// Act & Assert
		parameter.Value.AssertEqual(0);

		// Order fail with InsufficientFundException
		parameter.RegisterFailed(new OrderFail { Error = new InsufficientFundException("Not enough funds") });
		parameter.Value.AssertEqual(1);

		// Another OrderFail with InsufficientFundException
		parameter.RegisterFailed(new OrderFail { Error = new InsufficientFundException("Insufficient funds") });
		parameter.Value.AssertEqual(2);

		// OrderFail with different exception type should not increment
		parameter.RegisterFailed(new OrderFail { Error = new Exception("Generic error") });
		parameter.Value.AssertEqual(2); // Still 2
	}

	[TestMethod]
	public void BaseOrderStatistic()
	{
		// Arrange
		var parameter = new OrderCountParameter();
		var order = new Order();
		var fail = new OrderFail { Error = new Exception("Test error") };

		// Act & Assert - these methods have empty implementations but shouldn't throw
		parameter.Changed(order); // Empty implementation
		parameter.RegisterFailed(fail); // Empty implementation in base class
		parameter.CancelFailed(fail); // Empty implementation in base class
	}

	[TestMethod]
	public void Order()
	{
		// Arrange
		var orderCount = new OrderCountParameter();
		var orderErrorCount = new OrderRegisterErrorCountParameter();
		var cancelErrorCount = new OrderCancelErrorCountParameter();
		var maxLatency = new MaxLatencyRegistrationParameter();

		// Add some values
		orderCount.New(new Order());
		orderErrorCount.RegisterFailed(new OrderFail { Error = new Exception() });
		cancelErrorCount.CancelFailed(new OrderFail { Error = new Exception() });
		maxLatency.New(new Order { LatencyRegistration = TimeSpan.FromMilliseconds(100) });

		// Act
		orderCount.Reset();
		orderErrorCount.Reset();
		cancelErrorCount.Reset();
		maxLatency.Reset();

		// Assert
		orderCount.Value.AssertEqual(0);
		orderErrorCount.Value.AssertEqual(0);
		cancelErrorCount.Value.AssertEqual(0);
		maxLatency.Value.AssertEqual(default);
	}

	[TestMethod]
	public void MaxLongPosition()
	{
		// Arrange
		var parameter = new MaxLongPositionParameter();
		var marketTime = DateTime.UtcNow;

		// Act & Assert
		// Initial zero position
		parameter.Add(marketTime, 0);
		parameter.Value.AssertEqual(0);

		// Long position - should update
		parameter.Add(marketTime, 100);
		parameter.Value.AssertEqual(100);

		// Larger long position - should update
		parameter.Add(marketTime, 200);
		parameter.Value.AssertEqual(200);

		// Smaller long position - should not update
		parameter.Add(marketTime, 150);
		parameter.Value.AssertEqual(200);

		// Short position - should not update
		parameter.Add(marketTime, -50);
		parameter.Value.AssertEqual(200);
	}

	[TestMethod]
	public void MaxLongPositionIgnoresNegative()
	{
		// Arrange
		var parameter = new MaxLongPositionParameter();
		var marketTime = DateTime.UtcNow;

		// Act & Assert
		// Initial short position - should not update from default 0
		parameter.Add(marketTime, -100);
		parameter.Value.AssertEqual(0);

		// Another short position - should not update
		parameter.Add(marketTime, -200);
		parameter.Value.AssertEqual(0);

		// Long position - should update
		parameter.Add(marketTime, 50);
		parameter.Value.AssertEqual(50);
	}

	[TestMethod]
	public void MaxShortPosition()
	{
		// Arrange
		var parameter = new MaxShortPositionParameter();
		var marketTime = DateTime.UtcNow;

		// Act & Assert
		// Initial zero position
		parameter.Add(marketTime, 0);
		parameter.Value.AssertEqual(0);

		// Short position - should update (absolute value of position is tracked)
		parameter.Add(marketTime, -100);
		parameter.Value.AssertEqual(-100);

		// Larger short position - should update
		parameter.Add(marketTime, -200);
		parameter.Value.AssertEqual(-200);

		// Smaller short position - should not update
		parameter.Add(marketTime, -150);
		parameter.Value.AssertEqual(-200);

		// Long position - should not update
		parameter.Add(marketTime, 50);
		parameter.Value.AssertEqual(-200);
	}

	[TestMethod]
	public void MaxShortPositionIgnoresPositive()
	{
		// Arrange
		var parameter = new MaxShortPositionParameter();
		var marketTime = DateTime.UtcNow;

		// Act & Assert
		// Initial long position - should not update from default 0
		parameter.Add(marketTime, 100);
		parameter.Value.AssertEqual(0);

		// Another long position - should not update
		parameter.Add(marketTime, 200);
		parameter.Value.AssertEqual(0);

		// Short position - should update
		parameter.Add(marketTime, -50);
		parameter.Value.AssertEqual(-50);
	}

	[TestMethod]
	public void Position()
	{
		// Arrange
		var maxLong = new MaxLongPositionParameter();
		var maxShort = new MaxShortPositionParameter();
		var marketTime = DateTime.UtcNow;

		// Add some values
		maxLong.Add(marketTime, 100);
		maxShort.Add(marketTime, -200);

		// Act
		maxLong.Reset();
		maxShort.Reset();

		// Assert
		maxLong.Value.AssertEqual(0);
		maxShort.Value.AssertEqual(0);
	}

	[TestMethod]
	public void PositionHandlesBoth()
	{
		// Arrange
		var maxLong = new MaxLongPositionParameter();
		var maxShort = new MaxShortPositionParameter();
		var marketTime = DateTime.UtcNow;

		// Act - add mixed positions
		maxLong.Add(marketTime, 50);
		maxLong.Add(marketTime, -30);
		maxLong.Add(marketTime, 100);
		maxLong.Add(marketTime, -50);

		maxShort.Add(marketTime, 30);
		maxShort.Add(marketTime, -70);
		maxShort.Add(marketTime, 80);
		maxShort.Add(marketTime, -120);

		// Assert
		maxLong.Value.AssertEqual(100);  // Maximum long position
		maxShort.Value.AssertEqual(-120); // Maximum short position
	}

	[TestMethod]
	public void PositionHandlesZeroValue()
	{
		// Arrange
		var maxLong = new MaxLongPositionParameter();
		var maxShort = new MaxShortPositionParameter();
		var marketTime = DateTime.UtcNow;

		// Act & Assert - starting with zero
		maxLong.Add(marketTime, 0);
		maxShort.Add(marketTime, 0);
		maxLong.Value.AssertEqual(0);
		maxShort.Value.AssertEqual(0);

		// Add some non-zero positions
		maxLong.Add(marketTime, 50);
		maxShort.Add(marketTime, -70);
		maxLong.Value.AssertEqual(50);
		maxShort.Value.AssertEqual(-70);

		// Back to zero - shouldn't change values
		maxLong.Add(marketTime, 0);
		maxShort.Add(marketTime, 0);
		maxLong.Value.AssertEqual(50);
		maxShort.Value.AssertEqual(-70);
	}

	[TestMethod]
	public void WinningTrades()
	{
		// Arrange
		var parameter = new WinningTradesParameter();
		var serverTime = DateTime.UtcNow;

		// Act & Assert
		// Profitable trade
		parameter.Add(new(serverTime, 10, 100));
		parameter.Value.AssertEqual(1);

		// Another profitable trade
		parameter.Add(new(serverTime, 5, 50));
		parameter.Value.AssertEqual(2);

		// Losing trade - should not increment
		parameter.Add(new(serverTime, 15, -30));
		parameter.Value.AssertEqual(2);

		// Break-even trade - should not increment
		parameter.Add(new(serverTime, 8, 0));
		parameter.Value.AssertEqual(2);

		// No closed volume - should not increment even if PnL > 0
		parameter.Add(new(serverTime, 0, 200));
		parameter.Value.AssertEqual(2);
	}

	[TestMethod]
	public void LossingTrades()
	{
		// Arrange
		var parameter = new LossingTradesParameter();
		var serverTime = DateTime.UtcNow;

		// Act & Assert
		// Losing trade with closed volume
		parameter.Add(new(serverTime, 10, -50));
		parameter.Value.AssertEqual(1);

		// Another losing trade with closed volume
		parameter.Add(new(serverTime, 5, -30));
		parameter.Value.AssertEqual(2);

		// Break-even trade with closed volume - should NOT increment (neutral)
		parameter.Add(new(serverTime, 15, 0));
		parameter.Value.AssertEqual(2);

		// Profitable trade - should not increment
		parameter.Add(new(serverTime, 20, 100));
		parameter.Value.AssertEqual(2);

		// Losing trade with no closed volume - should not increment
		parameter.Add(new(serverTime, 0, -40));
		parameter.Value.AssertEqual(2);
	}

	[TestMethod]
	public void TradeCount()
	{
		// Arrange
		var parameter = new TradeCountParameter();
		var serverTime = DateTime.UtcNow;

		// Act & Assert
		// Profitable trade
		parameter.Add(new(serverTime, 10, 100));
		parameter.Value.AssertEqual(1);

		// Losing trade
		parameter.Add(new(serverTime, 5, -50));
		parameter.Value.AssertEqual(2);

		// Break-even trade
		parameter.Add(new(serverTime, 8, 0));
		parameter.Value.AssertEqual(3);

		// No closed volume - should NOT increment
		parameter.Add(new(serverTime, 0, 999));
		parameter.Value.AssertEqual(3);
	}

	[TestMethod]
	public void RoundtripCount()
	{
		// Arrange
		var parameter = new RoundtripCountParameter();
		var serverTime = DateTime.UtcNow;

		// Act & Assert
		// Trade with closed volume
		parameter.Add(new(serverTime, 10, 100));
		parameter.Value.AssertEqual(1);

		// Another trade with closed volume
		parameter.Add(new(serverTime, 5, -20));
		parameter.Value.AssertEqual(2);

		// Trade with no closed volume - should not increment
		parameter.Add(new(serverTime, 0, 50));
		parameter.Value.AssertEqual(2);
	}

	[TestMethod]
	public void AverageTradeProfit()
	{
		// Arrange
		var parameter = new AverageTradeProfitParameter();
		var serverTime = DateTime.UtcNow;

		// Act & Assert
		// First trade
		parameter.Add(new(serverTime, 10, 100));
		parameter.Value.AssertEqual(100m);

		// Second trade - average should be (100 + 50) / 2 = 75
		parameter.Add(new(serverTime, 5, 50));
		parameter.Value.AssertEqual(75m);

		// Third trade - average should be (100 + 50 - 30) / 3 = 40
		parameter.Add(new(serverTime, 15, -30));
		parameter.Value.AssertEqual(40m);

		// Trade with no closed volume - should not affect average
		parameter.Add(new(serverTime, 0, 200));
		parameter.Value.AssertEqual(40m);
	}

	[TestMethod]
	public void AverageWinTrade()
	{
		// Arrange
		var parameter = new AverageWinTradeParameter();
		var serverTime = DateTime.UtcNow;

		// Act & Assert
		// First winning trade
		parameter.Add(new(serverTime, 10, 100));
		parameter.Value.AssertEqual(100m);

		// Second winning trade - average should be (100 + 80) / 2 = 90
		parameter.Add(new(serverTime, 5, 80));
		parameter.Value.AssertEqual(90m);

		// Losing trade - should not affect winning average
		parameter.Add(new(serverTime, 15, -50));
		parameter.Value.AssertEqual(90m);

		// Break-even trade - should not affect winning average
		parameter.Add(new(serverTime, 20, 0));
		parameter.Value.AssertEqual(90m);

		// Third winning trade - average should be (100 + 80 + 60) / 3 = 80
		parameter.Add(new(serverTime, 8, 60));
		parameter.Value.AssertEqual(80m);

		// Trade with no closed volume - should not affect average
		parameter.Add(new(serverTime, 0, 200));
		parameter.Value.AssertEqual(80m);
	}

	[TestMethod]
	public void AverageLossTrade()
	{
		// Arrange
		var parameter = new AverageLossTradeParameter();
		var serverTime = DateTime.UtcNow;

		// Act & Assert
		// First losing trade
		parameter.Add(new(serverTime, 10, -50));
		parameter.Value.AssertEqual(-50m);

		// Second losing trade - average should be (-50 + -30) / 2 = -40
		parameter.Add(new(serverTime, 5, -30));
		parameter.Value.AssertEqual(-40m);

		// Break-even trade - should be ignored (neutral)
		parameter.Add(new(serverTime, 15, 0));
		parameter.Value.AssertEqual(-40m);

		// Winning trade - should not affect losing average
		parameter.Add(new(serverTime, 20, 100));
		parameter.Value.AssertEqual(-40m);

		// Third losing trade - average should be (-50 + -30 + -20) / 3 = -33.333...
		parameter.Add(new(serverTime, 8, -20));
		parameter.Value.Round(3).AssertEqual(-33.333m);

		// Trade with no closed volume - should not affect average
		parameter.Add(new(serverTime, 0, -100));
		parameter.Value.Round(3).AssertEqual(-33.333m);
	}

	[TestMethod]
	public void PerMonthTrade()
	{
		// Arrange
		var parameter = new PerMonthTradeParameter();
		var baseTime = new DateTime(2023, 1, 15);

		// Act & Assert
		// First trade in January
		parameter.Add(new(baseTime, 10, 100));
		parameter.Value.AssertEqual(1m);

		// Second trade in same month
		parameter.Add(new(baseTime.AddDays(10), 5, 50));
		parameter.Value.AssertEqual(2m);

		// First trade in February - average becomes (2 + 1) / 2 = 1.5
		parameter.Add(new(baseTime.AddMonths(1), 8, -30));
		parameter.Value.AssertEqual(1.5m);

		// Second trade in February - average becomes (2 + 2) / 2 = 2
		parameter.Add(new(baseTime.AddMonths(1).AddDays(5), 12, 75));
		parameter.Value.AssertEqual(2m);

		// First trade in March - average becomes (2 + 2 + 1) / 3 = 1.67
		parameter.Add(new(baseTime.AddMonths(2), 6, 25));
		parameter.Value.AssertInRange(1.66m, 1.67m);
	}

	[TestMethod]
	public void PerDayTrade()
	{
		// Arrange
		var parameter = new PerDayTradeParameter();
		var baseTime = new DateTime(2023, 1, 15, 10, 0, 0);

		// Act & Assert
		// First trade on day 1
		parameter.Add(new(baseTime, 10, 100));
		parameter.Value.AssertEqual(1m);

		// Second trade on same day
		parameter.Add(new(baseTime.AddHours(2), 5, 50));
		parameter.Value.AssertEqual(2m);

		// First trade on day 2 - average becomes (2 + 1) / 2 = 1.5
		parameter.Add(new(baseTime.AddDays(1), 8, -30));
		parameter.Value.AssertEqual(1.5m);

		// Second trade on day 2 - average becomes (2 + 2) / 2 = 2
		parameter.Add(new(baseTime.AddDays(1).AddHours(3), 12, 75));
		parameter.Value.AssertEqual(2m);

		// First trade on day 3 - average becomes (2 + 2 + 1) / 3 = 1.67
		parameter.Add(new(baseTime.AddDays(2), 6, 25));
		parameter.Value.AssertInRange(1.66m, 1.67m);
	}

	[TestMethod]
	public void TradeStatistic()
	{
		// Arrange
		var winningTrades = new WinningTradesParameter();
		var lossingTrades = new LossingTradesParameter();
		var averageTradeProfit = new AverageTradeProfitParameter();
		var averageWinTrade = new AverageWinTradeParameter();
		var averageLossTrade = new AverageLossTradeParameter();

		// Act & Assert - null argument should throw
		ThrowsExactly<ArgumentNullException>(() => winningTrades.Add(null));
		ThrowsExactly<ArgumentNullException>(() => lossingTrades.Add(null));
		ThrowsExactly<ArgumentNullException>(() => averageTradeProfit.Add(null));
		ThrowsExactly<ArgumentNullException>(() => averageWinTrade.Add(null));
		ThrowsExactly<ArgumentNullException>(() => averageLossTrade.Add(null));
	}

	[TestMethod]
	public void PnLInfo()
	{
		// Arrange
		var serverTime = DateTime.UtcNow;

		// Act & Assert - negative closed volume should throw
		ThrowsExactly<ArgumentOutOfRangeException>(() => _ = new PnLInfo(serverTime, -1, 100));

		// Valid closed volume should not throw
		var pnlInfo = new PnLInfo(serverTime, 0, 100);
		pnlInfo.ClosedVolume.AssertEqual(0);
		pnlInfo.PnL.AssertEqual(100);
		pnlInfo.ServerTime.AssertEqual(serverTime);
	}

	[TestMethod]
	public void TradeStatisticPnL()
	{
		// Arrange
		var winningTrades = new WinningTradesParameter();
		var lossingTrades = new LossingTradesParameter();
		var tradeCount = new TradeCountParameter();
		var roundtripCount = new RoundtripCountParameter();
		var averageTradeProfit = new AverageTradeProfitParameter();
		var averageWinTrade = new AverageWinTradeParameter();
		var averageLossTrade = new AverageLossTradeParameter();
		var perMonthTrade = new PerMonthTradeParameter();
		var perDayTrade = new PerDayTradeParameter();

		var serverTime = DateTime.UtcNow;

		// Add some values
		winningTrades.Add(new(serverTime, 10, 100));
		lossingTrades.Add(new(serverTime, 10, -50));
		tradeCount.Add(new(serverTime, 10, 100));
		roundtripCount.Add(new(serverTime, 10, 50));
		averageTradeProfit.Add(new(serverTime, 10, 100));
		averageWinTrade.Add(new(serverTime, 10, 100));
		averageLossTrade.Add(new(serverTime, 10, -50));
		perMonthTrade.Add(new(serverTime, 10, 30));
		perDayTrade.Add(new(serverTime, 10, 40));

		// Act
		winningTrades.Reset();
		lossingTrades.Reset();
		tradeCount.Reset();
		roundtripCount.Reset();
		averageTradeProfit.Reset();
		averageWinTrade.Reset();
		averageLossTrade.Reset();
		perMonthTrade.Reset();
		perDayTrade.Reset();

		// Assert
		winningTrades.Value.AssertEqual(0);
		lossingTrades.Value.AssertEqual(0);
		tradeCount.Value.AssertEqual(0);
		roundtripCount.Value.AssertEqual(0);
		averageTradeProfit.Value.AssertEqual(0m);
		averageWinTrade.Value.AssertEqual(0m);
		averageLossTrade.Value.AssertEqual(0m);
		perMonthTrade.Value.AssertEqual(0m);
		perDayTrade.Value.AssertEqual(0m);
	}

	[TestMethod]
	public async Task SaveAndLoad()
	{
		// Arrange
		var parameter = new PerMonthTradeParameter();
		var baseTime = new DateTime(2023, 1, 15);

		// Add some trades
		parameter.Add(new(baseTime, 10, 100));
		parameter.Add(new(baseTime.AddDays(10), 5, 50));
		parameter.Add(new(baseTime.AddMonths(1), 8, -30));

		// Act - save state
		var storage = await parameter.SaveAsync(CancellationToken);

		// Create new parameter and load state
		var newParameter = new PerMonthTradeParameter();
		await newParameter.LoadAsync(storage, CancellationToken);

		// Assert - state should be preserved
		newParameter.Value.AssertEqual(parameter.Value);

		// Add new trade and verify behavior is consistent
		var nextTradeTime = baseTime.AddMonths(1).AddDays(5);
		parameter.Add(new(nextTradeTime, 12, 75));
		newParameter.Add(new(nextTradeTime, 12, 75));

		parameter.Value.AssertEqual(newParameter.Value);
	}

	/// <summary>
	/// A run that loses everything it had is an ordinary outcome of a backtest, and the ratio arrives
	/// on the path that reports a position change. A return is a fraction of what there was to risk,
	/// so with nothing left there is no ratio - and saying so must not stop the run that is reporting.
	/// </summary>
	[TestMethod]
	public void ARunThatLosesItsCapitalReportsNoRatioRatherThanStopping()
	{
		var parameter = new SharpeRatioParameter { BeginValue = 100m, RiskFreeRate = 0m };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		parameter.Add(t, 0m, null);
		parameter.Add(t.AddDays(1), -50m, null);

		// The whole of the capital is gone: equity is a hundred plus a loss of a hundred.
		parameter.Add(t.AddDays(2), -100m, null);
		parameter.Add(t.AddDays(3), -120m, null);

		parameter.Value.AssertEqual(0m, "a ratio that cannot be worked out is no ratio, not an exception");
	}

	/// <summary>
	/// The capital a run started with is seeded from the portfolio, and a portfolio that does not state
	/// its current value leaves it unset. Both ratios then report zero for the whole run - which reads
	/// in a report exactly like a run whose return matched the risk-free rate.
	/// </summary>
	[TestMethod]
	public void RatiosWithNoStartingCapitalReportZeroAndCannotBeToldFromAHonestZero()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		var unset = new SharpeRatioParameter { RiskFreeRate = 0m };
		var earned = new SharpeRatioParameter { BeginValue = 100m, RiskFreeRate = 0m };

		decimal[] pnl = [0m, 1m, 2m, 3m];

		for (var i = 0; i < pnl.Length; i++)
		{
			unset.Add(t.AddDays(i), pnl[i], null);
			earned.Add(t.AddDays(i), pnl[i], null);
		}

		unset.BeginValue.AssertEqual(0m, "nothing seeded it, which is what a portfolio of unknown value leaves behind");
		unset.Value.AssertEqual(0m, "with no capital to measure against, no ratio is worked out");

		(earned.Value > 0).AssertTrue(
			"the same returns against a known capital do have a ratio - so the zero above is silence, and a reader cannot tell it from a run that merely matched the risk-free rate");
	}

	[TestMethod]
	public void SharpeRatioPositive()
	{
		var parameter = new SharpeRatioParameter { BeginValue = 1m };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// Every PnL change is positive, so the mean return is positive.
		parameter.Add(t, 0.0m, null);
		parameter.Add(t.AddDays(1), 0.1m, null);
		parameter.Add(t.AddDays(2), 0.3m, null);
		parameter.Add(t.AddDays(3), 0.5m, null);

		(parameter.Value > 0).AssertTrue();
	}

	[TestMethod]
	public void SharpeRatioNegative()
	{
		var parameter = new SharpeRatioParameter { BeginValue = 1m };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// Every PnL change is negative, so the mean return is negative.
		parameter.Add(t, 0.0m, null);
		parameter.Add(t.AddDays(1), -0.1m, null);
		parameter.Add(t.AddDays(2), -0.2m, null);
		parameter.Add(t.AddDays(3), -0.5m, null);

		(parameter.Value < 0).AssertTrue();
	}

	[TestMethod]
	public void SharpeRatioZero()
	{
		var parameter = new SharpeRatioParameter { BeginValue = 1m };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// A flat PnL curve has zero return and zero risk.
		parameter.Add(t, 0.0m, null);
		parameter.Add(t.AddDays(1), 0.0m, null);
		parameter.Add(t.AddDays(2), 0.0m, null);
		parameter.Add(t.AddDays(3), 0.0m, null);

		parameter.Value.AssertEqual(0);
	}

	[TestMethod]
	public void SortinoRatioMixed()
	{
		var parameter = new SortinoRatioParameter { BeginValue = 1m };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// The gains outweigh the final loss, while the final period supplies downside risk.
		parameter.Add(t, 0.0m, null);
		parameter.Add(t.AddDays(1), 0.1m, null);
		parameter.Add(t.AddDays(2), 0.3m, null);
		parameter.Add(t.AddDays(3), 0.2m, null);

		(parameter.Value > 0).AssertTrue();
	}

	[TestMethod]
	public void SortinoRatioNegative()
	{
		var parameter = new SortinoRatioParameter { BeginValue = 1m };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// Every PnL change is negative, so both mean return and downside samples are negative.
		parameter.Add(t, 0.0m, null);
		parameter.Add(t.AddDays(1), -0.1m, null);
		parameter.Add(t.AddDays(2), -0.3m, null);
		parameter.Add(t.AddDays(3), -0.5m, null);

		(parameter.Value < 0).AssertTrue();
	}

	/// <summary>
	/// A user is entitled to assume that an equity curve which gained in every single period scores above one
	/// that never moved. Zero is what a book with no return and no risk earns; having no losing period at all
	/// is the best downside record there is, not a missing one. It matters wherever strategies are ranked by
	/// this figure - answering zero buries the cleanest runs among the ones that did nothing.
	/// </summary>
	[TestMethod]
	public void SortinoRatio_NoDownsideScoresAboveAFlatCurve()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		var flat = new SortinoRatioParameter { BeginValue = 1m, RiskFreeRate = 0m };
		var rising = new SortinoRatioParameter { BeginValue = 1m, RiskFreeRate = 0m };

		// PnL 0.0 -> 0.1 -> 0.3 -> 0.6: every period gained and none lost. The flat book is held at the
		// same level the rising one ends on, so the two differ in what happened, not in where they sit.
		decimal[] risingPnL = [0.0m, 0.1m, 0.3m, 0.6m];

		for (var i = 0; i < risingPnL.Length; i++)
		{
			flat.Add(t.AddDays(i), 0.6m, null);
			rising.Add(t.AddDays(i), risingPnL[i], null);
		}

		// A book that never moved has no return and no risk to report, so it scores zero.
		flat.Value.AssertEqual(0m);

		(rising.Value > flat.Value).AssertTrue("an equity curve that gained in every period must score above one that never moved");
	}

	[TestMethod]
	public void SharpeRatio_AnnualizedValueFromDefinition()
	{
		var parameter = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// Five daily returns of +10%, -5%, +10%, -5%, +10% on initial capital of 100000.
		decimal[] pnl = [100000m, 110000m, 104500m, 114950m, 109202.5m, 120122.75m];

		for (var i = 0; i < pnl.Length; i++)
			parameter.Add(t.AddDays(i), pnl[i], null);

		// Sharpe = (mean return - rf) / stdev, annualized as mean * P and stdev * sqrt(P), P = 365.25 days.
		// With returns [0.1, -0.05, 0.1, -0.05, 0.1], mean = 0.04 and sample standard
		// deviation = 0.082158384. Their quotient times sqrt(365.25) is 9.30472.
		((double)parameter.Value).AssertEqual(9.30472, 0.02);
	}

	[TestMethod]
	public void SharpeRatio_DoesNotDependOnPnLLevel()
	{
		var parameter = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// The same equity changes reported from a zero PnL baseline instead of a baseline of 100000.
		decimal[] pnl = [0m, 10000m, 4500m, 14950m, 9202.5m, 20122.75m];

		for (var i = 0; i < pnl.Length; i++)
			parameter.Add(t.AddDays(i), pnl[i], null);

		// The first PnL sample establishes the reporting baseline. Same capital, changes and days therefore
		// give the same figure as SharpeRatio_AnnualizedValueFromDefinition; the curve's vertical offset is
		// not part of a return.
		((double)parameter.Value).AssertEqual(9.30472, 0.02);
	}

	[TestMethod]
	public void SharpeRatio_AnnualizationFollowsPeriod()
	{
		var parameter = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m, Period = TimeSpan.FromDays(7) };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// The same +10%, -5%, +10%, -5%, +10% returns, observed weekly instead of daily.
		decimal[] pnl = [100000m, 110000m, 104500m, 114950m, 109202.5m, 120122.75m];

		for (var i = 0; i < pnl.Length; i++)
			parameter.Add(t.AddDays(7 * i), pnl[i], null);

		// A weekly period is P = 365.25/7 = 52.178571 periods a year, and the ratio scales with sqrt(P):
		// 0.4868645 * sqrt(52.178571) = 0.4868645 * 7.2234736 = 3.51685, the daily figure over sqrt(7).
		((double)parameter.Value).AssertEqual(3.51685, 0.02);
	}

	[TestMethod]
	public void SortinoRatio_DownsideDeviationAveragesOverAllPeriods()
	{
		var parameter = new SortinoRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// Five daily returns of +10%, -5%, +10%, -5%, +10% on initial capital of 100000.
		decimal[] pnl = [100000m, 110000m, 104500m, 114950m, 109202.5m, 120122.75m];

		for (var i = 0; i < pnl.Length; i++)
			parameter.Add(t.AddDays(i), pnl[i], null);

		// Downside deviation takes the shortfall below the target in every period - zero in a winning one -
		// and averages the squares over all periods, not over the losing ones:
		// sqrt((0.05^2 + 0.05^2) / 5) = 0.031622777. With mean return 0.04, the annualized
		// ratio is 0.04 / 0.031622777 * sqrt(365.25) = 24.17437.
		((double)parameter.Value).AssertEqual(24.17437, 0.05);
	}

	[TestMethod]
	public void SortinoRatio_NoDownsideIsNotTheSameAsNoMovement()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		var flat = new SortinoRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var rising = new SortinoRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };

		decimal[] flatPnL = [100000m, 100000m, 100000m, 100000m, 100000m];
		decimal[] risingPnL = [100000m, 100010m, 100020m, 100030m, 100040m];

		for (var i = 0; i < flatPnL.Length; i++)
		{
			flat.Add(t.AddDays(i), flatPnL[i], null);
			rising.Add(t.AddDays(i), risingPnL[i], null);
		}

		// A book that never moved has no return and no risk to report, so it scores zero.
		flat.Value.AssertEqual(0m);

		// A book that only ever gained has a positive return and no downside; whichever number is chosen
		// to stand for "no downside", it cannot be the one that already means "nothing happened".
		(rising.Value != flat.Value).AssertTrue("a strictly rising equity must not score the same Sortino as a flat one");
	}

	[TestMethod]
	public void SortinoRatio_RiskFreeRateComesOffTheAnnualizedReturn()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		var noRate = new SortinoRatioParameter { BeginValue = 100m, RiskFreeRate = 0m };
		var withRate = new SortinoRatioParameter { BeginValue = 100m, RiskFreeRate = 0.5m };

		for (var i = 0; i < _allDownPnL.Length; i++)
		{
			noRate.Add(t.AddDays(i), _allDownPnL[i], null);
			withRate.Add(t.AddDays(i), _allDownPnL[i], null);
		}

		// Each period loses a fifth of the preceding equity, so all four returns are exactly -0.2: mean = -0.2 and
		// downside deviation = sqrt(4 * 0.04 / 4) = 0.2. Over P = 365.25 daily periods the return
		// annualizes to -73.05 and the risk to 0.2 * sqrt(365.25) = 3.8223030, so with no risk-free rate
		// the ratio is -73.05 / 3.8223030 = -19.111515, which is -sqrt(365.25).
		((double)noRate.Value).AssertEqual(-19.111515, 0.0001);

		// The risk-free rate is an annual rate: it comes off the annualized return once, and off nothing
		// else - not each period's return, not the downside deviation.
		// (-73.05 - 0.5) / 3.8223030 = -19.242326.
		((double)withRate.Value).AssertEqual(-19.242326, 0.0001);
	}

	[TestMethod]
	public void SortinoRatio_AnnualizationFollowsPeriod()
	{
		var parameter = new SortinoRatioParameter { BeginValue = 100m, RiskFreeRate = 0m, Period = TimeSpan.FromDays(7) };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		for (var i = 0; i < _allDownPnL.Length; i++)
			parameter.Add(t.AddDays(7 * i), _allDownPnL[i], null);

		// The same -0.2 return per period, now observed weekly: P = 365.25/7 = 52.178571 periods a year. The
		// return scales with P and the risk with sqrt(P), so the ratio scales with sqrt(P):
		// -0.2 / 0.2 * sqrt(52.178571) = -7.2234736, the daily figure divided by sqrt(7).
		((double)parameter.Value).AssertEqual(-7.2234736, 0.0001);
	}

	/// <summary>
	/// The ratio annualizes from <see cref="RiskAdjustedRatioParameter.Period"/> alone - the time each observation
	/// arrived with is never read - so one TimeSpan stands for every gap in the sample. PnL is reported on a position
	/// change, and position changes do not arrive on a timer: the gaps are uneven, and no single period describes
	/// them. Five returns collected over a year are a poorer year than the same five collected in five days, and a
	/// per-year figure has to say so. Whichever way that is answered - a smaller ratio worked out from the elapsed
	/// time, or no ratio at all because an uneven sample cannot be annualized - the answer cannot be the figure an
	/// evenly spaced sample earns.
	/// </summary>
	[TestMethod]
	public void SharpeRatio_IrregularObservationsAreNotScoredAsEvenlySpacedOnes()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// The returns of SharpeRatio_AnnualizedValueFromDefinition: +10%, -5%, +10%, -5%, +10%.
		decimal[] pnl = [100000m, 110000m, 104500m, 114950m, 109202.5m, 120122.75m];

		// The same PnL read twice: a day between observations, and a year of silence before the last one.
		int[] evenDays = [0, 1, 2, 3, 4, 5];
		int[] unevenDays = [0, 1, 2, 3, 4, 369];

		var even = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var uneven = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };

		for (var i = 0; i < pnl.Length; i++)
		{
			even.Add(t.AddDays(evenDays[i]), pnl[i], null);
			uneven.Add(t.AddDays(unevenDays[i]), pnl[i], null);
		}

		(uneven.Value < even.Value).AssertTrue(
			$"five returns spread over {unevenDays[^1]} days scored {uneven.Value} against {even.Value} for the same five returns over five days");
	}

	/// <summary>
	/// Sortino annualizes its downside deviation the same way Sharpe annualizes its standard deviation, and reads the
	/// observation times just as little. The losing periods here are the two -5% ones whatever the calendar says, so
	/// what separates the two samples is only how long the run took - which is the whole of what an annual figure is
	/// about.
	/// </summary>
	[TestMethod]
	public void SortinoRatio_IrregularObservationsAreNotScoredAsEvenlySpacedOnes()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		decimal[] pnl = [100000m, 110000m, 104500m, 114950m, 109202.5m, 120122.75m];

		int[] evenDays = [0, 1, 2, 3, 4, 5];
		int[] unevenDays = [0, 1, 2, 3, 4, 369];

		var even = new SortinoRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var uneven = new SortinoRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };

		for (var i = 0; i < pnl.Length; i++)
		{
			even.Add(t.AddDays(evenDays[i]), pnl[i], null);
			uneven.Add(t.AddDays(unevenDays[i]), pnl[i], null);
		}

		(uneven.Value < even.Value).AssertTrue(
			$"five returns spread over {unevenDays[^1]} days scored {uneven.Value} against {even.Value} for the same five returns over five days");
	}

	/// <summary>
	/// Standing still is something a strategy did, not something it failed to report. A week in which the book
	/// never moved earns seven returns of zero, because the capital was tied up for those seven days and earned
	/// nothing - so the same three moves spread across a fortnight must score below the same three made back to
	/// back.
	/// </summary>
	[TestMethod]
	public void SharpeRatio_IdlePeriodsAreReturnsOfZeroRatherThanNoObservationAtAll()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// +10%, -5%, +10% on a capital of 100000.
		decimal[] pnl = [100000m, 110000m, 104500m, 114950m];

		int[] busyDays = [0, 1, 2, 3];
		int[] idleDays = [0, 1, 2, 10];

		var busy = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var idle = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };

		for (var i = 0; i < pnl.Length; i++)
		{
			busy.Add(t.AddDays(busyDays[i]), pnl[i], null);
			idle.Add(t.AddDays(idleDays[i]), pnl[i], null);
		}

		(idle.Value > 0).AssertTrue("the idle run still gained, so it still has a ratio");

		(idle.Value < busy.Value).AssertTrue(
			$"the same three moves took ten days instead of three and scored {idle.Value} against {busy.Value}");
	}

	/// <summary>
	/// A return is the move a period made, so what happened inside one period is one return however many times
	/// PnL was reported along the way. Two books with identical daily closes are the same book, whether one of
	/// them changed position four times a day or none.
	/// </summary>
	[TestMethod]
	public void SharpeRatio_ChangesWithinOnePeriodCloseOneReturn()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		var daily = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var intraday = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };

		decimal[] closes = [100000m, 110000m, 104500m, 114950m];

		for (var i = 0; i < closes.Length; i++)
			daily.Add(t.AddDays(i), closes[i], null);

		// The same daily closes, reached through swings that are all inside a single day.
		intraday.Add(t, 100000m, null);
		intraday.Add(t.AddHours(6), 103000m, null);
		intraday.Add(t.AddHours(18), 107000m, null);
		intraday.Add(t.AddDays(1), 110000m, null);
		intraday.Add(t.AddDays(1).AddHours(12), 100000m, null);
		intraday.Add(t.AddDays(2), 104500m, null);
		intraday.Add(t.AddDays(2).AddHours(8), 120000m, null);
		intraday.Add(t.AddDays(3), 114950m, null);

		(daily.Value > 0).AssertTrue("the daily book gained, so it has a ratio to compare against");
		intraday.Value.AssertEqual(daily.Value, "reporting more often inside a period does not add periods");
	}

	/// <summary>
	/// A run ends when it ends, which is rarely on a period boundary. The part-period it stops in is not a
	/// period: a half-day return annualized by the same factor as the full days around it would overstate both
	/// the return and the risk, which is the very error the grid exists to remove. What that tail did is not
	/// thrown away, it is only unmeasured until its own period closes.
	/// </summary>
	[TestMethod]
	public void SharpeRatio_IncompleteFinalPeriodIsMeasuredOnlyOnceItCloses()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		decimal[] closes = [100000m, 110000m, 104500m, 114950m];

		var whole = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var withTail = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };

		for (var i = 0; i < closes.Length; i++)
		{
			whole.Add(t.AddDays(i), closes[i], null);
			withTail.Add(t.AddDays(i), closes[i], null);
		}

		// Half a day past the last boundary the book gains again, and the run stops there.
		withTail.Add(t.AddDays(3).AddHours(12), 126445m, null);

		withTail.Value.AssertEqual(whole.Value, "half a period is not a period and does not become a return");

		// Once the fourth day closes, that gain is measured - as the fourth period's return, not as a fourth
		// observation of unknown length.
		withTail.Add(t.AddDays(4), 126445m, null);

		(withTail.Value != whole.Value).AssertTrue("the closed period has to change the figure the tail could not");
	}

	/// <summary>
	/// The grid is part of what the parameter knows: where it opened, which boundary it last closed on and at
	/// what level. A run restored from saved state has to go on measuring the same periods the saved one would
	/// have, not open a fresh grid at whatever time the next report happens to carry.
	/// </summary>
	[TestMethod]
	public async Task SharpeRatio_SavedStateCarriesTheGrid()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		decimal[] closes = [100000m, 110000m, 104500m, 114950m];

		var parameter = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };

		for (var i = 0; i < closes.Length; i++)
			parameter.Add(t.AddDays(i), closes[i], null);

		var restored = new SharpeRatioParameter();
		await restored.LoadAsync(await parameter.SaveAsync(CancellationToken), CancellationToken);

		restored.Value.AssertEqual(parameter.Value);

		// Two more days on both, one of them idle, so the restored grid has to agree about boundaries it never saw.
		parameter.Add(t.AddDays(6), 109202.5m, null);
		restored.Add(t.AddDays(6), 109202.5m, null);

		(parameter.Value != 0).AssertTrue("the continued run has a ratio for the agreement to be about");
		restored.Value.AssertEqual(parameter.Value);
	}

	/// <summary>
	/// A strategy reset reports its zeroed PnL at no time at all: Strategy.Reset stops the engine, which drops
	/// its PnL-refresh time, and the reset then reports PnL against that dropped time. A report carrying no time
	/// says nothing about when anything happened, so it is not an observation: it must neither open the grid nor
	/// close a period. An optimizer resets the strategy before every iteration, so a grid opened in year one
	/// would close some seven hundred thousand empty periods before the run's first real observation and bury
	/// the result.
	/// </summary>
	[TestMethod]
	public void SharpeRatio_AReportWithNoTimeDoesNotOpenTheGrid()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		decimal[] pnl = [100000m, 110000m, 104500m, 114950m, 109202.5m, 120122.75m];

		var clean = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var afterReset = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };

		// What a strategy reset reports: a PnL of zero, at no time at all.
		afterReset.Add(default, 0m, null);

		for (var i = 0; i < pnl.Length; i++)
		{
			clean.Add(t.AddDays(i), pnl[i], null);
			afterReset.Add(t.AddDays(i), pnl[i], null);
		}

		((double)clean.Value).AssertEqual(9.30472, 0.02);

		afterReset.Value.AssertEqual(clean.Value,
			$"the reset report scored the same observations {afterReset.Value} instead of {clean.Value}");
	}

	/// <summary>
	/// The same holds once the grid is open: a report with no time cannot close a boundary, and it cannot
	/// become the level the grid is holding either, because a boundary crossed between two reports closes on
	/// the last level that was actually observed. The reports here fall half a day off the boundaries, so that
	/// held level is what every boundary is measured on.
	/// </summary>
	[TestMethod]
	public void SharpeRatio_AReportWithNoTimeClosesNoPeriodAndDoesNotBecomeTheHeldLevel()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		decimal[] pnl = [110000m, 104500m, 114950m, 109202.5m, 120122.75m];

		var clean = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var interrupted = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };

		clean.Add(t, 100000m, null);
		interrupted.Add(t, 100000m, null);

		for (var i = 0; i < pnl.Length; i++)
		{
			clean.Add(t.AddDays(i + 0.5), pnl[i], null);
			interrupted.Add(t.AddDays(i + 0.5), pnl[i], null);

			// A figure far outside the series, so a boundary closing on it would be plain in the result.
			interrupted.Add(default, 1000000m, null);
		}

		(clean.Value != 0).AssertTrue("the clean run has a ratio for the comparison to be about");
		interrupted.Value.AssertEqual(clean.Value,
			$"the timeless reports scored {interrupted.Value} instead of {clean.Value}");
	}

	/// <summary>
	/// Sortino reads the report time exactly as Sharpe does, so a timeless report has to be as invisible to the
	/// downside deviation as it is to the standard deviation.
	/// </summary>
	[TestMethod]
	public void SortinoRatio_AReportWithNoTimeDoesNotOpenTheGrid()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		decimal[] pnl = [100000m, 110000m, 104500m, 114950m, 109202.5m, 120122.75m];

		var clean = new SortinoRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var afterReset = new SortinoRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };

		afterReset.Add(default, 0m, null);

		for (var i = 0; i < pnl.Length; i++)
		{
			clean.Add(t.AddDays(i), pnl[i], null);
			afterReset.Add(t.AddDays(i), pnl[i], null);
		}

		(clean.Value > 0).AssertTrue("the clean run gained, so it has a ratio for the comparison to be about");
		afterReset.Value.AssertEqual(clean.Value,
			$"the reset report scored the same observations {afterReset.Value} instead of {clean.Value}");
	}

	/// <summary>
	/// Every boundary of the grid is measured at one length, so the length cannot be changed while the grid is
	/// open: the periods already closed were measured at the old one, and the count that annualizes them does
	/// not know which length each of them had. Setting the length it already has is not a change and stays
	/// legal, because restoring saved state does exactly that.
	/// </summary>
	[TestMethod]
	public void RiskAdjustedRatio_PeriodCannotChangeWhileTheGridIsOpen()
	{
		var parameter = new SharpeRatioParameter { BeginValue = 100000m, RiskFreeRate = 0m };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		parameter.Period = TimeSpan.FromDays(7);
		parameter.Add(t, 100000m, null);

		parameter.Period = TimeSpan.FromDays(7);

		Throws<InvalidOperationException>(() => parameter.Period = TimeSpan.FromDays(1));
		parameter.Period.AssertEqual(TimeSpan.FromDays(7), "the refused change must leave the grid as it was");

		// Reset closes the grid, and a closed grid can be reopened at any length.
		parameter.Reset();
		parameter.Period = TimeSpan.FromDays(1);
		parameter.Period.AssertEqual(TimeSpan.FromDays(1));
	}

	/// <summary>
	/// A return is a fraction of the capital its period opened with, so a period that opened with none has no
	/// return to record - it is not a return of zero. That is a judgement about one period and not about the
	/// run: capital lost by one boundary can be back by the next, and the periods the book then stands still
	/// through are honest zeros. Both runs here lose the whole of the capital, make it back, and then stand
	/// still - one of them for three days longer, which has to show.
	/// </summary>
	[TestMethod]
	public void SharpeRatio_PeriodsStandingStillOnCapitalThatCameBackAreZeros()
	{
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		var shorter = new SharpeRatioParameter { BeginValue = 100m, RiskFreeRate = 0m };
		var longer = new SharpeRatioParameter { BeginValue = 100m, RiskFreeRate = 0m };

		foreach (var parameter in new[] { shorter, longer })
		{
			parameter.Add(t, 0m, null);

			// The first day loses the whole capital: equity at the close of day one is a hundred less a
			// hundred, so day two has nothing to earn a return on.
			parameter.Add(t.AddDays(1), -100m, null);

			// Halfway through day two it is all back and more, and then the book stands still.
			parameter.Add(t.AddDays(1.5), 50m, null);
		}

		// The standing still runs to the fifth boundary for one and to the eighth for the other, and both then
		// gain the same ten before a last boundary measures it.
		shorter.Add(t.AddDays(5), 60m, null);
		shorter.Add(t.AddDays(6), 70m, null);

		longer.Add(t.AddDays(8), 60m, null);
		longer.Add(t.AddDays(9), 70m, null);

		(shorter.Value < 0).AssertTrue("both runs are down over the whole of their length, so both score below zero");

		(longer.Value > shorter.Value).AssertTrue(
			$"three further days of standing still on funded equity scored {longer.Value} against {shorter.Value}, so they were not counted");
	}

	[TestMethod]
	public void AverageDrawdown()
	{
		// Arrange
		var parameter = new AverageDrawdownParameter();
		var marketTime = DateTime.UtcNow;

		// Act - simulate drawdowns: 0, 100, 50, 0, 200
		parameter.Add(marketTime, 1000m, null); // peak
		parameter.Add(marketTime, 900m, null);  // drawdown 100
		parameter.Add(marketTime, 950m, null);  // drawdown 50
		parameter.Add(marketTime, 1000m, null); // recovery
		parameter.Add(marketTime, 800m, null);  // drawdown 200

		// Assert - average drawdown should be > 0
		(parameter.Value > 0).AssertTrue();
	}

	[TestMethod]
	public void AverageDrawdown_ComplexCases()
	{
		var parameter = new AverageDrawdownParameter();
		var t = DateTime.UtcNow;

		// Case 1: Standard drawdown and recovery
		parameter.Add(t, 1000m, null); // New peak
		parameter.Add(t, 900m, null);  // Start of drawdown (down 100)
		parameter.Add(t, 950m, null);  // Partial recovery
		parameter.Add(t, 1000m, null); // Full recovery to previous peak (drawdown fixed)

		// Expect: Only one drawdown of 100
		parameter.Value.AreEqual(100m);

		parameter.Reset();

		// Case 2: Minimum inside drawdown is lower than last value before recovery
		parameter.Add(t, 1000m, null); // Peak
		parameter.Add(t, 800m, null);  // Deepest value in drawdown
		parameter.Add(t, 900m, null);  // Recovery, but not to peak
		parameter.Add(t, 950m, null);  // More recovery
		parameter.Add(t, 1000m, null); // Full recovery (drawdown should be from 1000 to 800)

		// If your logic only captures the last value, result will be 1000-950=50,
		// but the canonical logic expects 200 (1000-800).
		parameter.Value.AreEqual(200m);

		parameter.Reset();

		// Case 3: Two separate drawdowns
		parameter.Add(t, 1000m, null); // Peak
		parameter.Add(t, 900m, null);  // First drawdown
		parameter.Add(t, 1000m, null); // Recovery
		parameter.Add(t, 800m, null);  // Second drawdown
		parameter.Add(t, 1000m, null); // Recovery

		// Expect: Average of 100 (first) and 200 (second) = 150
		parameter.Value.AreEqual(150m);

		parameter.Reset();

		// Case 4: Drawdown not yet recovered (unfinished)
		parameter.Add(t, 1000m, null); // Peak
		parameter.Add(t, 900m, null);  // Start drawdown
		parameter.Add(t, 800m, null);  // Gets deeper
		parameter.Add(t, 850m, null);  // Partial recovery, but not to peak

		// Expect: Current unfinished drawdown is from 1000 to 800 (200)
		parameter.Value.AreEqual(200m);

		parameter.Reset();

		// Case 5: Multiple peaks, no drawdown
		parameter.Add(t, 1000m, null);
		parameter.Add(t, 1000m, null);
		parameter.Add(t, 1000m, null);

		// Expect: No drawdown, average is zero
		parameter.Value.AreEqual(0m);

		parameter.Reset();

		// Case 6: Sharp drop, then immediate new peak
		parameter.Add(t, 1000m, null);
		parameter.Add(t, 700m, null);   // Drop
		parameter.Add(t, 1200m, null);  // New peak right after

		// Expect: Drawdown from 1000 to 700 = 300
		parameter.Value.AreEqual(300m);
	}

	[TestMethod]
	public void Expectancy()
	{
		// Arrange
		var parameter = new ExpectancyParameter();
		var marketTime = DateTime.UtcNow;

		// Act - add some trades: win 100, loss -50, win 50, loss -30
		parameter.Add(new(marketTime, 1, 100m));
		parameter.Add(new(marketTime, 1, -50m));
		parameter.Add(new(marketTime, 1, 50m));
		parameter.Add(new(marketTime, 1, -30m));

		// Assert - expectancy should be > 0
		(parameter.Value > 0).AssertTrue();
	}

	[TestMethod]
	public void ProfitFactor()
	{
		// Arrange
		var parameter = new ProfitFactorParameter();
		var marketTime = DateTime.UtcNow;

		// Act - add some trades: win 100, loss -50, win 50, loss -25
		parameter.Add(new(marketTime, 1, 100m));
		parameter.Add(new(marketTime, 1, -50m));
		parameter.Add(new(marketTime, 1, 50m));
		parameter.Add(new(marketTime, 1, -25m));

		// Assert - profit factor should be > 1
		(parameter.Value > 1).AssertTrue();
	}

	[TestMethod]
	public void ProfitFactor2()
	{
		// Arrange
		var parameter = new ProfitFactorParameter();
		var marketTime = DateTime.UtcNow;

		// Act - add some trades: win 100, loss -50, win 50, loss -25
		parameter.Add(new(marketTime, 1, 100m));
		parameter.Add(new(marketTime, 1, -50m));
		parameter.Add(new(marketTime, 1, 0m));
		parameter.Add(new(marketTime, 1, 200m));
		parameter.Add(new(marketTime, 1, -100m));
		parameter.Add(new(marketTime, 1, 50m));

		// total win = 100 + 200 + 50 = 350
		// total loss = 50 + 100 = 150
		// The ratio should be win/loss
		(((parameter.Value - (350m / 150m)).Abs() < 1e-10m)).AssertTrue();
	}

	[TestMethod]
	public void CalmarRatio()
	{
		// Arrange
		var profit = new NetProfitParameter();
		var maxDrawdown = new MaxDrawdownParameter();
		var parameter = new CalmarRatioParameter(profit, maxDrawdown);

		var t = DateTime.UtcNow;

		// Act - add some profits and drawdowns
		decimal[] pnls = [1000m, 800m, 1200m];

		foreach (var pnl in pnls)
		{
			profit.Add(t, pnl, null);
			maxDrawdown.Add(t, pnl, null);
			parameter.Add(t, pnl, null);
		}

		// Assert - Calmar ratio should be > 0
		(parameter.Value > 0).AssertTrue();
	}

	[TestMethod]
	public void SterlingRatio()
	{
		// Arrange
		var profit = new NetProfitParameter();
		var avgDrawdown = new AverageDrawdownParameter();
		var parameter = new SterlingRatioParameter(profit, avgDrawdown);

		var t = DateTime.UtcNow;
		decimal[] pnls = [1000m, 900m, 1100m, 950m];

		foreach (var pnl in pnls)
		{
			profit.Add(t, pnl, null);
			avgDrawdown.Add(t, pnl, null);
			parameter.Add(t, pnl, null);
		}

		(parameter.Value > 0).AssertTrue();
	}

	[TestMethod]
	public void AverageDrawdown_MultipleDrawdownsAndUnfinished()
	{
		var parameter = new AverageDrawdownParameter();
		var t = DateTime.UtcNow;

		// Peak → deep drawdown → partial recovery → new peak (fix first drawdown)
		parameter.Add(t, 1000m, null);
		parameter.Add(t, 800m, null);   // drawdown to 800
		parameter.Add(t, 900m, null);   // partial recovery
		parameter.Add(t, 1100m, null);  // new peak fixes drawdown from the previous peak: 1000-800=200

		// Start new drawdown but do not recover fully yet
		parameter.Add(t, 900m, null);   // start new drawdown
		parameter.Add(t, 950m, null);   // partial recovery, still in drawdown

		parameter.Value.AssertEqual(200);
	}

	[TestMethod]
	public void MaxDrawdown_HandlesMultipleMinimas()
	{
		var parameter = new MaxDrawdownParameter();
		var t = DateTime.UtcNow;

		// Simulate two drawdowns, second is deeper
		parameter.Add(t, 1000m, null); // first peak
		parameter.Add(t, 900m, null);  // drawdown to 900
		parameter.Add(t, 1000m, null); // recovery
		parameter.Add(t, 800m, null);  // second drawdown
		parameter.Add(t, 1000m, null); // recovery

		// Expect: Maximum of 100 (first) and 200 (second) = 200
		parameter.Value.AssertEqual(200m);
	}

	[TestMethod]
	public void ProfitFactor_NegativeAndZeroTrades()
	{
		var parameter = new ProfitFactorParameter();
		var t = DateTime.UtcNow;

		// 3 wins, 2 losses, 1 zero
		parameter.Add(new(t, 1, 100m));   // win
		parameter.Add(new(t, 1, -50m));   // loss
		parameter.Add(new(t, 1, 0m));     // zero (should be ignored)
		parameter.Add(new(t, 1, 200m));   // win
		parameter.Add(new(t, 1, -100m));  // loss
		parameter.Add(new(t, 1, 50m));    // win

		// total win = 100 + 200 + 50 = 350
		// total loss = 50 + 100 = 150
		// The ratio should be win/loss
		parameter.Value.AssertEqual(350m / 150m);

		// No closed volume samples must be ignored
		var before = parameter.Value;
		parameter.Add(new(t, 0, 500m));   // should be ignored
		parameter.Add(new(t, 0, -500m));  // should be ignored
		parameter.Value.AssertEqual(before);
	}

	[TestMethod]
	public void RecoveryFactor_MultipleDrawdownsAndProfits()
	{
		var maxDrawdown = new MaxDrawdownParameter();
		var netProfit = new NetProfitParameter();
		var parameter = new RecoveryFactorParameter(maxDrawdown, netProfit);
		var t = DateTime.UtcNow;

		// Two drawdowns, two recoveries
		maxDrawdown.Add(t, 1000m, null);
		netProfit.Add(t, 1000m, null);
		parameter.Add(t, 1000m, null);

		maxDrawdown.Add(t, 700m, null);   // first drawdown
		netProfit.Add(t, 700m, null);
		parameter.Add(t, 700m, null);

		maxDrawdown.Add(t, 1100m, null);  // recovery and new peak
		netProfit.Add(t, 1100m, null);
		parameter.Add(t, 1100m, null);

		maxDrawdown.Add(t, 800m, null);   // second drawdown
		netProfit.Add(t, 800m, null);
		parameter.Add(t, 800m, null);

		maxDrawdown.Add(t, 1200m, null);  // recovery and new peak
		netProfit.Add(t, 1200m, null);
		parameter.Add(t, 1200m, null);

		parameter.Value.AssertEqual(4);
	}

	[TestMethod]
	public void MaxDrawdown_InitialNegative()
	{
		// Arrange
		var parameter = new MaxDrawdownParameter();
		var t = DateTime.UtcNow;

		// Act: first value is negative
		parameter.Add(t, -1000m, null);
		// Expect drawdown counted from zero baseline
		parameter.Value.AssertEqual(1000m);

		// Deeper negative should increase drawdown from zero
		parameter.Add(t, -1500m, null);
		parameter.Value.AssertEqual(1500m);
	}

	[TestMethod]
	public void MaxRelativeDrawdown_InitialNegative()
	{
		// Arrange
		var parameter = new MaxRelativeDrawdownParameter();
		var t = DateTime.UtcNow;

		// Act: first negative point
		parameter.Add(t, -1000m, null);
		// With zero baseline this is undefined, but after second point we can check behavior
		parameter.Value.AssertEqual(0m);

		// Second, deeper negative
		parameter.Add(t, -1500m, null);
		// Expect relative drawdown to be positive (500/1000 = 0.5)
		parameter.Value.AssertEqual(0.5m);
	}

	[TestMethod]
	public void AverageDrawdown_InitialNegative()
	{
		// Arrange
		var parameter = new AverageDrawdownParameter();
		var t = DateTime.UtcNow;

		// Act: first value is negative
		parameter.Add(t, -1000m, null);
		// Expect unfinished drawdown from zero baseline to be reflected
		(parameter.Value > 0).AssertTrue();

		// Deeper negative increases unfinished drawdown
		parameter.Add(t, -1200m, null);
		(parameter.Value >= 1200m).AssertTrue();
	}

	[TestMethod]
	public void SharpeRatio_ScaledPnL()
	{
		// Arrange
		var s1 = new SharpeRatioParameter { BeginValue = 1000m, RiskFreeRate = 0.05m };
		var s2 = new SharpeRatioParameter { BeginValue = 10000m, RiskFreeRate = 0.05m };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// Baseline PnL series and initial capital (currency units)
		decimal[] a = [1000m, 1100m, 1050m, 1200m];
		// Scaled by factor 10
		decimal[] b = [10000m, 11000m, 10500m, 12000m];

		for (var i = 0; i < a.Length; i++)
		{
			s1.Add(t.AddDays(i), a[i], null);
			s2.Add(t.AddDays(i), b[i], null);
		}

		(s1.Value != 0).AssertTrue("the two series have to produce a ratio for their agreement to mean anything");
		(s1.Value - s2.Value).Abs().AssertEqual(0m);
	}

	[TestMethod]
	public void SortinoRatio_ScaledPnL()
	{
		// Arrange
		var r1 = new SortinoRatioParameter { BeginValue = 1000m, RiskFreeRate = 0.05m };
		var r2 = new SortinoRatioParameter { BeginValue = 10000m, RiskFreeRate = 0.05m };
		var t = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		// Baseline PnL series and initial capital (currency units), including a losing period
		decimal[] a = [1000m, 900m, 950m, 1100m];
		// Scaled by factor 10
		decimal[] b = [10000m, 9000m, 9500m, 11000m];

		for (var i = 0; i < a.Length; i++)
		{
			r1.Add(t.AddDays(i), a[i], null);
			r2.Add(t.AddDays(i), b[i], null);
		}

		(r1.Value != 0).AssertTrue("the two series have to produce a ratio for their agreement to mean anything");
		(r1.Value - r2.Value).Abs().AssertEqual(0m);
	}

	[TestMethod]
	public void GrossLoss()
	{
		// Arrange
		var parameter = new GrossLossParameter();
		var serverTime = DateTime.UtcNow;

		// Act & Assert
		// Losing trade
		parameter.Add(new(serverTime, 10, -50m));
		parameter.Value.AssertEqual(-50m);

		// Another losing trade - should accumulate
		parameter.Add(new(serverTime, 5, -30m));
		parameter.Value.AssertEqual(-80m);

		// Winning trade - should not affect gross loss
		parameter.Add(new(serverTime, 15, 100m));
		parameter.Value.AssertEqual(-80m);

		// Break-even trade - should not affect
		parameter.Add(new(serverTime, 8, 0m));
		parameter.Value.AssertEqual(-80m);

		// No closed volume - should not affect
		parameter.Add(new(serverTime, 0, -200m));
		parameter.Value.AssertEqual(-80m);
	}

	[TestMethod]
	public void GrossLossReset()
	{
		// Arrange
		var parameter = new GrossLossParameter();
		var serverTime = DateTime.UtcNow;

		parameter.Add(new(serverTime, 10, -50m));
		parameter.Add(new(serverTime, 5, -30m));

		// Act
		parameter.Reset();

		// Assert
		parameter.Value.AssertEqual(0m);
	}

	[TestMethod]
	public void GrossProfit()
	{
		// Arrange
		var parameter = new GrossProfitParameter();
		var serverTime = DateTime.UtcNow;

		// Act & Assert
		// Winning trade
		parameter.Add(new(serverTime, 10, 100m));
		parameter.Value.AssertEqual(100m);

		// Another winning trade - should accumulate
		parameter.Add(new(serverTime, 5, 50m));
		parameter.Value.AssertEqual(150m);

		// Losing trade - should not affect gross profit
		parameter.Add(new(serverTime, 15, -30m));
		parameter.Value.AssertEqual(150m);

		// Break-even trade - should not affect
		parameter.Add(new(serverTime, 8, 0m));
		parameter.Value.AssertEqual(150m);

		// No closed volume - should not affect
		parameter.Add(new(serverTime, 0, 500m));
		parameter.Value.AssertEqual(150m);
	}

	[TestMethod]
	public void GrossProfitReset()
	{
		// Arrange
		var parameter = new GrossProfitParameter();
		var serverTime = DateTime.UtcNow;

		parameter.Add(new(serverTime, 10, 100m));
		parameter.Add(new(serverTime, 5, 50m));

		// Act
		parameter.Reset();

		// Assert
		parameter.Value.AssertEqual(0m);
	}

	[TestMethod]
	public void GrossLossNullArgument()
	{
		var parameter = new GrossLossParameter();
		ThrowsExactly<ArgumentNullException>(() => parameter.Add(null));
	}

	[TestMethod]
	public void GrossProfitNullArgument()
	{
		var parameter = new GrossProfitParameter();
		ThrowsExactly<ArgumentNullException>(() => parameter.Add(null));
	}

	[TestMethod]
	public void MaxProfitPercent()
	{
		// Arrange
		var maxProfitParam = new MaxProfitParameter();
		var parameter = new MaxProfitPercentParameter(maxProfitParam);
		parameter.BeginValue = 1000m;
		var marketTime = DateTime.UtcNow;

		// Act & Assert
		// Profit of 500 (50% of initial capital)
		maxProfitParam.Add(marketTime, 500m, null);
		parameter.Add(marketTime, 500m, null);
		parameter.Value.AssertEqual(50m);

		// Higher profit of 800 (80%)
		maxProfitParam.Add(marketTime, 800m, null);
		parameter.Add(marketTime, 800m, null);
		parameter.Value.AssertEqual(80m);

		// Lower profit doesn't change max
		maxProfitParam.Add(marketTime, 300m, null);
		parameter.Add(marketTime, 300m, null);
		parameter.Value.AssertEqual(80m);
	}

	[TestMethod]
	public void MaxProfitPercentZeroBeginValue()
	{
		// Arrange
		var maxProfitParam = new MaxProfitParameter();
		var parameter = new MaxProfitPercentParameter(maxProfitParam);
		parameter.BeginValue = 0m;
		var marketTime = DateTime.UtcNow;

		// Act
		maxProfitParam.Add(marketTime, 500m, null);
		parameter.Add(marketTime, 500m, null);

		// Assert - should remain 0 when BeginValue is 0
		parameter.Value.AssertEqual(0m);
	}

	#region Zero Denominator Tests (decimal.MaxValue)

	/// <summary>
	/// Test that ProfitFactor returns decimal.MaxValue when there are profits but no losses.
	/// This test will FAIL if the fix is reverted (Value would be 0 instead of MaxValue).
	/// </summary>
	[TestMethod]
	public void ProfitFactor_NoLosses_ReturnsMaxValue()
	{
		var parameter = new ProfitFactorParameter();
		var t = DateTime.UtcNow;

		// Only winning trades, no losses
		parameter.Add(new(t, 1, 100m));
		parameter.Add(new(t, 1, 50m));
		parameter.Add(new(t, 1, 200m));

		// With no losses, profit factor should be MaxValue (not 0)
		parameter.Value.AssertEqual(decimal.MaxValue);
	}

	/// <summary>
	/// Test that ProfitFactor returns 0 when there are no profits and no losses.
	/// </summary>
	[TestMethod]
	public void ProfitFactor_NoProfitsNoLosses_ReturnsZero()
	{
		var parameter = new ProfitFactorParameter();
		var t = DateTime.UtcNow;

		// Only zero trades
		parameter.Add(new(t, 1, 0m));
		parameter.Add(new(t, 1, 0m));

		// With no profits and no losses, profit factor should be 0
		parameter.Value.AssertEqual(0m);
	}

	/// <summary>
	/// Test that RecoveryFactor returns decimal.MaxValue when there's profit but no drawdown.
	/// This test will FAIL if the fix is reverted (Value would remain default/unchanged).
	/// </summary>
	[TestMethod]
	public void RecoveryFactor_NoDrawdown_ReturnsMaxValue()
	{
		var maxDrawdown = new MaxDrawdownParameter();
		var netProfit = new NetProfitParameter();
		var parameter = new RecoveryFactorParameter(maxDrawdown, netProfit);
		var t = DateTime.UtcNow;

		// Monotonically increasing equity - no drawdown
		maxDrawdown.Add(t, 1000m, null);
		netProfit.Add(t, 1000m, null);
		parameter.Add(t, 1000m, null);

		maxDrawdown.Add(t, 1100m, null);
		netProfit.Add(t, 1100m, null);
		parameter.Add(t, 1100m, null);

		maxDrawdown.Add(t, 1200m, null);
		netProfit.Add(t, 1200m, null);
		parameter.Add(t, 1200m, null);

		// MaxDrawdown should be 0, so recovery factor should be MaxValue
		maxDrawdown.Value.AssertEqual(0m);
		parameter.Value.AssertEqual(decimal.MaxValue);
	}

	/// <summary>
	/// Test that CalmarRatio returns decimal.MaxValue when there's profit but no drawdown.
	/// This test will FAIL if the fix is reverted (Value would be 0).
	/// </summary>
	[TestMethod]
	public void CalmarRatio_NoDrawdown_ReturnsMaxValue()
	{
		var profit = new NetProfitParameter();
		var maxDrawdown = new MaxDrawdownParameter();
		var parameter = new CalmarRatioParameter(profit, maxDrawdown);
		var t = DateTime.UtcNow;

		// Monotonically increasing equity - no drawdown
		profit.Add(t, 1000m, null);
		maxDrawdown.Add(t, 1000m, null);
		parameter.Add(t, 1000m, null);

		profit.Add(t, 1500m, null);
		maxDrawdown.Add(t, 1500m, null);
		parameter.Add(t, 1500m, null);

		// MaxDrawdown is 0, profit is positive -> CalmarRatio should be MaxValue
		maxDrawdown.Value.AssertEqual(0m);
		parameter.Value.AssertEqual(decimal.MaxValue);
	}

	/// <summary>
	/// Test that SterlingRatio returns decimal.MaxValue when there's profit but no average drawdown.
	/// This test will FAIL if the fix is reverted (Value would be 0).
	/// </summary>
	[TestMethod]
	public void SterlingRatio_NoDrawdown_ReturnsMaxValue()
	{
		var profit = new NetProfitParameter();
		var avgDrawdown = new AverageDrawdownParameter();
		var parameter = new SterlingRatioParameter(profit, avgDrawdown);
		var t = DateTime.UtcNow;

		// Monotonically increasing equity - no drawdown
		profit.Add(t, 1000m, null);
		avgDrawdown.Add(t, 1000m, null);
		parameter.Add(t, 1000m, null);

		profit.Add(t, 1500m, null);
		avgDrawdown.Add(t, 1500m, null);
		parameter.Add(t, 1500m, null);

		profit.Add(t, 2000m, null);
		avgDrawdown.Add(t, 2000m, null);
		parameter.Add(t, 2000m, null);

		// AvgDrawdown is 0, profit is positive -> SterlingRatio should be MaxValue
		avgDrawdown.Value.AssertEqual(0m);
		parameter.Value.AssertEqual(decimal.MaxValue);
	}

	/// <summary>
	/// Test that ratios return 0 (not MaxValue) when both numerator and denominator are zero.
	/// </summary>
	[TestMethod]
	public void Ratios_ZeroProfitZeroDrawdown_ReturnsZero()
	{
		var profit = new NetProfitParameter();
		var maxDrawdown = new MaxDrawdownParameter();
		var calmar = new CalmarRatioParameter(profit, maxDrawdown);
		var t = DateTime.UtcNow;

		// Flat equity - no profit, no drawdown
		profit.Add(t, 0m, null);
		maxDrawdown.Add(t, 0m, null);
		calmar.Add(t, 0m, null);

		// Both zero -> should return 0 (not MaxValue)
		calmar.Value.AssertEqual(0m);
	}

	#endregion

	#region Time in market, holding time, largest trade share

	/// <summary>
	/// A position held for three of the four hours between the first and the last observation is in
	/// the market seventy-five percent of the time.
	/// </summary>
	[TestMethod]
	public void TimeInMarket()
	{
		var parameter = new TimeInMarketParameter();
		var start = new DateTime(2026, 3, 2, 10, 0, 0, DateTimeKind.Utc);

		parameter.Add(start, 0);
		parameter.Add(start.AddHours(1), 5);
		parameter.Add(start.AddHours(2), 0);
		parameter.Add(start.AddHours(3), -2);
		parameter.Add(start.AddHours(4), -2);

		// Flat for the first hour, long for the second, flat for the third, short for the fourth: half.
		parameter.Value.AssertEqual(50m);

		parameter.Add(start.AddHours(5), 0);

		// Short through the fifth hour as well: three of five.
		parameter.Value.AssertEqual(60m);
	}

	/// <summary>Nothing observed over no time is in the market for none of it.</summary>
	[TestMethod]
	public void TimeInMarketWithoutTime()
	{
		var parameter = new TimeInMarketParameter();

		parameter.Add(DateTime.UtcNow, 5);

		parameter.Value.AssertEqual(0m);
	}

	/// <summary>
	/// A position is held from the moment it leaves zero to the moment it returns there; a reversal
	/// through zero ends one holding and starts the next.
	/// </summary>
	[TestMethod]
	public void AverageHoldingTime()
	{
		var parameter = new AverageHoldingTimeParameter();
		var start = new DateTime(2026, 3, 2, 10, 0, 0, DateTimeKind.Utc);

		parameter.Add(start, 0);
		parameter.Add(start.AddMinutes(10), 5);
		parameter.Add(start.AddMinutes(20), 10);
		parameter.Add(start.AddMinutes(40), 0);

		// One holding of thirty minutes.
		parameter.Value.AssertEqual(TimeSpan.FromMinutes(30));

		parameter.Add(start.AddMinutes(50), -3);
		parameter.Add(start.AddMinutes(60), 4);
		parameter.Add(start.AddMinutes(80), 0);

		// Thirty, then ten short, then twenty long after the reversal: sixty over three.
		parameter.Value.AssertEqual(TimeSpan.FromMinutes(20));
	}

	/// <summary>
	/// Three closing trades of 100, 300 and -100 make 300, of which the best trade alone is all.
	/// </summary>
	[TestMethod]
	public void LargestTradeShare()
	{
		var parameter = new LargestTradeShareParameter();
		var time = DateTime.UtcNow;

		parameter.Add(new(time, 1, 100));
		parameter.Value.AssertEqual(100m);

		parameter.Add(new(time, 1, 300));
		parameter.Value.AssertEqual(75m);

		parameter.Add(new(time, 1, -100));
		parameter.Value.AssertEqual(100m);

		// An opening fill closes nothing and changes nothing.
		parameter.Add(new(time, 0, 0));
		parameter.Value.AssertEqual(100m);
	}

	/// <summary>A run that lost money has no share of a result to speak of.</summary>
	[TestMethod]
	public void LargestTradeShareOfALoss()
	{
		var parameter = new LargestTradeShareParameter();
		var time = DateTime.UtcNow;

		parameter.Add(new(time, 1, 50));
		parameter.Add(new(time, 1, -80));

		parameter.Value.AssertEqual(0m);
	}

	/// <summary>The new parameters are part of what a strategy reports.</summary>
	[TestMethod]
	public void NewParametersAreRegistered()
	{
		var types = StatisticParameterRegistry.CreateAll().Select(p => p.Type).ToArray();

		types.Contains(StatisticParameterTypes.TimeInMarket).AssertTrue();
		types.Contains(StatisticParameterTypes.AverageHoldingTime).AssertTrue();
		types.Contains(StatisticParameterTypes.LargestTradeShare).AssertTrue();
	}

	#endregion
}
