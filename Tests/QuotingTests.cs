namespace StockSharp.Tests;

using StockSharp.Algo.Derivatives;
using StockSharp.Algo.Strategies.Quoting;

[TestClass]
public class QuotingTests : BaseTestClass
{
	private const decimal _lastTradePrice = 100.50m;
	private const decimal _lastTradeVolume = 100m;

	private static (
		Mock<IMarketDataProvider> mdProvider,
		Mock<IBlackScholes> blackScholes,
		Mock<IQuotingBehavior> behavior,
		Security security,
		Portfolio portfolio,
		QuoteChange[] bids,
		QuoteChange[] asks,
		QuotingEngine engine)
		CreateContext(DateTime? startedAt = null, Sides side = Sides.Buy, TimeSpan? timeout = null)
	{
		var mdProvider = new Mock<IMarketDataProvider>();
		var blackScholes = new Mock<IBlackScholes>();
		var behavior = new Mock<IQuotingBehavior>();

		var security = Helper.CreateSecurity();
		security.PriceStep = 0.01m;

		var portfolio = Helper.CreatePortfolio();

		var bids = new[]
		{
			new QuoteChange(100.50m, 1000),
			new QuoteChange(100.49m, 500),
			new QuoteChange(100.48m, 300)
		};

		var asks = new[]
		{
			new QuoteChange(100.51m, 800),
			new QuoteChange(100.52m, 400),
			new QuoteChange(100.53m, 200)
		};

		var engine = new QuotingEngine(
			behavior.Object,
			security,
			portfolio,
			side,
			100m,
			50m,
			timeout ?? TimeSpan.FromMinutes(5),
			mdProvider.Object,
			startedAt ?? DateTime.UtcNow
		);

		return (mdProvider, blackScholes, behavior, security, portfolio, bids, asks, engine);
	}

	[TestMethod]
	public void Market_CalculateBestPrice_Following_BuySide_ReturnsCorrectPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		IQuotingBehavior behavior = new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m), MarketPriceTypes.Following);
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertEqual(100.51m); // bestBidPrice + priceOffset
	}

	[TestMethod]
	public void Market_CalculateBestPrice_Following_SellSide_ReturnsCorrectPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		IQuotingBehavior behavior = new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m), MarketPriceTypes.Following);
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Sell, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertEqual(100.50m); // bestAskPrice - priceOffset
	}

	[TestMethod]
	public void Market_CalculateBestPrice_Opposite_BuySide_ReturnsCorrectPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		IQuotingBehavior behavior = new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m), MarketPriceTypes.Opposite);
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertEqual(100.52m); // bestAskPrice + priceOffset
	}

	[TestMethod]
	public void Market_CalculateBestPrice_Middle_ReturnsCorrectPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		IQuotingBehavior behavior = new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m), MarketPriceTypes.Middle);
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.52m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertEqual(100.52m); // (100.50 + 100.52) / 2 + 0.01 = 100.51 + 0.01
	}

	[TestMethod]
	public void Market_CalculateBestPrice_NoBestPrices_UsesLastTradePrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		IQuotingBehavior behavior = new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m), MarketPriceTypes.Following);
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, null, null, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertEqual(100.51m); // lastTradePrice + priceOffset
	}

	[TestMethod]
	public void Market_NeedQuoting_NoBestPrice_ReturnsNull()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m));
		
		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.50m, 1000, 1000, null);

		// Assert
		result.AssertNull();
	}

	[TestMethod]
	public void Market_NeedQuoting_NoCurrentPrice_ReturnsBestPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m));
		
		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, null, 1000, 1000, 100.50m);
		
		// Assert
		result.AssertEqual(100.50m);
	}

	[TestMethod]
	public void Market_NeedQuoting_PriceDifferenceExceedsOffset_ReturnsBestPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m));
		
		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.50m, 1000, 1000, 100.52m);
		
		// Assert
		result.AssertEqual(100.52m);
	}

	[TestMethod]
	public void Market_NeedQuoting_PriceDifferenceEqualsOffset_ReturnsBestPrice()
	{
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m));

		var result = behavior.NeedQuoting(
			security, mdProvider.Object, DateTime.UtcNow, 100.50m, 1000, 1000, 100.51m);

		result.AssertEqual(100.51m);
	}

	[TestMethod]
	public void Market_NeedQuoting_VolumeChanged_ReturnsBestPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m));
		
		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.50m, 1000, 1500, 100.50m);
		
		// Assert
		result.AssertEqual(100.50m);
	}

	[TestMethod]
	public void Market_NeedQuoting_NoChangeNeeded_ReturnsNull()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m));
		
		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.50m, 1000, 1000, 100.50m);

		// Assert
		result.AssertNull();
	}

	[TestMethod]
	public void Limit_CalculateBestPrice_AlwaysReturnsLimitPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		var limitPrice = 100.75m;
		IQuotingBehavior behavior = new LimitQuotingBehavior(limitPrice);
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, 100.50m, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertEqual(limitPrice);
	}

	[TestMethod]
	public void Limit_NeedQuoting_CurrentPriceEqualsBestPrice_SameVolume_ReturnsNull()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new LimitQuotingBehavior(100.75m);
		
		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.75m, 1000, 1000, 100.75m);
		
		// Assert
		result.AssertNull();
	}

	[TestMethod]
	public void Limit_NeedQuoting_CurrentPriceDifferent_ReturnsBestPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new LimitQuotingBehavior(100.75m);
		
		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.70m, 1000, 1000, 100.75m);
		
		// Assert
		result.AssertEqual(100.75m);
	}

	[TestMethod]
	public void BestByVolume_CalculateBestPrice_BuySide_VolumeThresholdExceeded_ReturnsCorrectPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		IQuotingBehavior behavior = new BestByVolumeQuotingBehavior(new Unit(1400m));
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertEqual(bids.ElementAt(1).Price); // Volume 1000 + 500 = 1500 > 1400, so second level price
	}

	[TestMethod]
	public void BestByVolume_CalculateBestPrice_SellSide_VolumeThresholdNotExceeded_ReturnsLastQuote()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		IQuotingBehavior behavior = new BestByVolumeQuotingBehavior(new Unit(1500m));
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Sell, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertEqual(asks.Last().Price); // Total volume 800+400+200 = 1400 < 1500, so last quote
	}

	[TestMethod]
	public void BestByVolume_CalculateBestPrice_NoQuotes_ReturnsLastTradePrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, asks, _) = CreateContext();
		IQuotingBehavior behavior = new BestByVolumeQuotingBehavior(new Unit(500m));
		var emptyQuotes = Array.Empty<QuoteChange>();
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, emptyQuotes, asks);
		
		// Assert
		result.AssertEqual(_lastTradePrice);
	}

	[TestMethod]
	public void Level_CalculateBestPrice_BuySide_ValidRange_ReturnsMidpoint()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		var level = new Range<int>(1, 2); // Levels 1-2
		IQuotingBehavior behavior = new LevelQuotingBehavior(level, false);
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertEqual(100.48m); // (100.49 + 100.48) / 2 = 100.485 -> 100.48
	}

	[TestMethod]
	public void Level_CalculateBestPrice_SellSide_ValidRange_ReturnsMidpoint()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		var level = new Range<int>(0, 1); // Levels 0-1
		IQuotingBehavior behavior = new LevelQuotingBehavior(level, false);
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Sell, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertEqual(100.52m); // (100.51 + 100.52) / 2 = 100.515 -> 100.52
	}

	[TestMethod]
	public void Level_CalculateBestPrice_MaxLevelOutOfRange_OwnLevelTrue_CreatesCustomLevel()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		var level = new Range<int>(1, 5); // Level 5 doesn't exist
		IQuotingBehavior behavior = new LevelQuotingBehavior(level, true);
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		var expectedToPrice = 100.49m + (-1) * 4 * 0.01m; // fromPrice + direction * length * pip
		var expectedResult = ((100.49m + expectedToPrice) / 2).Round(2); // ���������� �� 2 ������
		result.AssertEqual(expectedResult);
	}

	[TestMethod]
	public void Level_CalculateBestPrice_MaxLevelOutOfRange_OwnLevelFalse_UsesLastPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		var level = new Range<int>(1, 5); // Level 5 doesn't exist
		IQuotingBehavior behavior = new LevelQuotingBehavior(level, false);
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		var expectedResult = ((100.49m + 100.48m) / 2).Round(2); // (fromPrice + lastPrice) / 2, ���������� �� 2 ������
		result.AssertEqual(expectedResult);
	}

	[TestMethod]
	public void Level_CalculateBestPrice_NoQuotes_ReturnsLastTradePrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, asks, _) = CreateContext();
		var level = new Range<int>(0, 1);
		IQuotingBehavior behavior = new LevelQuotingBehavior(level, false);
		var emptyQuotes = Array.Empty<QuoteChange>();
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, emptyQuotes, asks);
		
		// Assert
		result.AssertEqual(_lastTradePrice);
	}

	[TestMethod]
	public void Level_CalculateBestPrice_MinLevelOutOfRange_ReturnsNull()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		var level = new Range<int>(10, 15); // No such levels exist
		IQuotingBehavior behavior = new LevelQuotingBehavior(level, false);
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertNull();
	}

	[TestMethod]
	public void LastTrade_CalculateBestPrice_AlwaysReturnsLastTradePrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		IQuotingBehavior behavior = new LastTradeQuotingBehavior(new Unit(0.01m));
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertEqual(_lastTradePrice);
	}

	[TestMethod]
	public void LastTrade_CalculateBestPrice_NoLastTradePrice_ReturnsNull()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		IQuotingBehavior behavior = new LastTradeQuotingBehavior(new Unit(0.01m));
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, null, null, 1, bids, asks);
		
		// Assert
		result.AssertNull();
	}

	[TestMethod]
	public void LastTrade_NeedQuoting_PriceDifferenceExceedsOffset_ReturnsBestPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new LastTradeQuotingBehavior(new Unit(0.01m));
		
		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.50m, 1000, 1000, 100.52m);
		
		// Assert
		result.AssertEqual(100.52m);
	}

	[TestMethod]
	public void LastTrade_Constructor_NullBestPriceOffset_CreatesDefaultUnit()
	{
		// Arrange & Act
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new LastTradeQuotingBehavior(null);
		
		// Assert - Should not throw
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100.50m, _lastTradeVolume, 1, [], []);
		
		result.AssertEqual(100.50m);
	}

	[TestMethod]
	public void TheorPrice_CalculateBestPrice_BuySide_ReturnsBestBidPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, bids, asks, _) = CreateContext();
		var range = new Range<Unit>(new Unit(-0.05m), new Unit(0.05m));
		IQuotingBehavior behavior = new TheorPriceQuotingBehavior(range);
		
		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, asks);
		
		// Assert
		result.AssertEqual(bids.First().Price);
	}

	[TestMethod]
	public void TheorPrice_NeedQuoting_NoTheorPrice_ReturnsNull()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		var range = new Range<Unit>(new Unit(-0.05m), new Unit(0.05m));
		IQuotingBehavior behavior = new TheorPriceQuotingBehavior(range);
		mdProvider
			.Setup(p => p.GetSecurityValue(security, Level1Fields.TheorPrice))
			.Returns((decimal?)null);
		
		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.50m, 1000, 1000, 100.50m);
		
		// Assert
		result.AssertNull();
		mdProvider.Verify(p => p.GetSecurityValue(security, Level1Fields.TheorPrice), Times.Once);
	}

	[TestMethod]
	public void VolatilityQuotesTheNearestTradableTickInsideTheModelRange()
	{
		var (data, model, _, security, _, _, _, _) = CreateContext();
		security.PriceStep = 10m;
		IQuotingBehavior behavior = new VolatilityQuotingBehavior(new(25m, 25.2m), model.Object);
		var time = new DateTime(2025, 4, 1, 10, 0, 0, DateTimeKind.Utc);

		decimal? Quote(decimal low, decimal high, decimal? current = null)
		{
			model.Setup(m => m.Premium(time, 0.25m, null)).Returns(low);
			model.Setup(m => m.Premium(time, 0.252m, null)).Returns(high);
			return behavior.NeedQuoting(security, data.Object, time, current, 1m, 1m, 5520m);
		}

		Quote(5088.044m, 5128.861m).AssertEqual(5110m);
		Quote(5088.044m, 5128.861m, 5110m).AssertNull();
		Quote(5114.07m, 5154.895m, 5110m).AssertEqual(5130m);
		Quote(5112m, 5116m).AssertNull();
		Quote(0m, 3m).AssertNull();
	}

	[TestMethod]
	public void TheoreticalPriceOffsetsAreQuotedOnTheOptionPriceGrid()
	{
		var (data, _, _, security, _, _, _, _) = CreateContext();
		security.PriceStep = 10m;
		data.Setup(p => p.GetSecurityValue(security, Level1Fields.TheorPrice)).Returns(5700m);
		IQuotingBehavior behavior = new TheorPriceQuotingBehavior(new(-24m, -8m));
		behavior.NeedQuoting(security, data.Object, DateTime.UtcNow, null, null, 1m, 5520m).AssertEqual(5680m);
	}

	[TestMethod]
	public void Volatility_NeedQuoting_PriceWithinRange_SameVolume_ReturnsNull()
	{
		// Arrange
		var (mdProvider, blackScholes, _, security, _, _, _, _) = CreateContext();
		var ivRange = new Range<decimal>(0.15m, 0.25m);
		IQuotingBehavior behavior = new VolatilityQuotingBehavior(ivRange, blackScholes.Object);
		var currentTime = DateTime.UtcNow;

		blackScholes.Setup(m => m.Premium(It.IsAny<DateTime>(), 0.0015m, null)).Returns(100.45m);
		blackScholes.Setup(m => m.Premium(It.IsAny<DateTime>(), 0.0025m, null)).Returns(100.55m);

		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, currentTime, 100.50m, 1000, 1000, 100.50m);
		
		// Assert
		result.AssertNull();
	}

	[TestMethod]
	public void Volatility_NeedQuoting_PriceOutsideRange_ReturnsAveragePrice()
	{
		// Arrange
		var (mdProvider, blackScholes, _, security, _, _, _, _) = CreateContext();
		var ivRange = new Range<decimal>(0.15m, 0.25m);
		IQuotingBehavior behavior = new VolatilityQuotingBehavior(ivRange, blackScholes.Object);
		var currentTime = DateTime.UtcNow;

		blackScholes.Setup(m => m.Premium(currentTime, 0.0015m, null)).Returns(100.45m); // minPrice
		blackScholes.Setup(m => m.Premium(currentTime, 0.0025m, null)).Returns(100.55m); // maxPrice
		
		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, currentTime, 100.40m, 1000, 1000, 100.50m);
		
		// Assert
		result.AssertEqual(100.50m); // (100.45 + 100.55) / 2
	}

	[TestMethod]
	public void Volatility_NeedQuoting_VolumeChanged_ReturnsCurrentPrice()
	{
		// Arrange
		var (mdProvider, blackScholes, _, security, _, _, _, _) = CreateContext();
		var ivRange = new Range<decimal>(0.15m, 0.25m);
		IQuotingBehavior behavior = new VolatilityQuotingBehavior(ivRange, blackScholes.Object);
		var currentTime = DateTime.UtcNow;

		blackScholes.Setup(m => m.Premium(currentTime, 0.0015m, null)).Returns(100.45m);
		blackScholes.Setup(m => m.Premium(currentTime, 0.0025m, null)).Returns(100.55m);
		
		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, currentTime, 100.50m, 1000, 1500, 100.50m);
		
		// Assert
		result.AssertEqual(100.50m);
	}

	[TestMethod]
	public void Volatility_Constructor_NullIvRange_ThrowsArgumentNullException()
	{
		// Arrange & Act & Assert
		var (_, blackScholes, _, _, _, _, _, _) = CreateContext();
		ThrowsExactly<ArgumentNullException>(() => 
			new VolatilityQuotingBehavior(null, blackScholes.Object));
	}

	[TestMethod]
	public void Volatility_Constructor_NullModel_ThrowsArgumentNullException()
	{
		// Arrange
		var ivRange = new Range<decimal>(0.15m, 0.25m);
		
		// Act & Assert
		ThrowsExactly<ArgumentNullException>(() => 
			new VolatilityQuotingBehavior(ivRange, null));
	}

	[TestMethod]
	public void Market_CalculateBestPrice_InvalidPriceType_ThrowsInvalidOperationException()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m), (MarketPriceTypes)999);
		
		// Act & Assert
		ThrowsExactly<InvalidOperationException>(() =>
			behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, [], []));
	}

	[TestMethod]
	public void Market_Constructor_NullPriceOffset_ThrowsArgumentNullException()
	{
		// Act & Assert
		ThrowsExactly<ArgumentNullException>(() => 
			new MarketQuotingBehavior(null, new Unit(0.01m)));
	}

	[TestMethod]
	public void Market_Constructor_NullBestPriceOffset_ThrowsArgumentNullException()
	{
		// Act & Assert
		ThrowsExactly<ArgumentNullException>(() => 
			new MarketQuotingBehavior(new Unit(0.01m), null));
	}

	[TestMethod]
	public void BestByVolume_Constructor_NullVolumeExchange_CreatesDefaultUnit()
	{
		// Arrange & Act
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new BestByVolumeQuotingBehavior(null);
		
		// Assert - Should not throw and behavior should work with default Unit
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1,
			[new QuoteChange(100.50m, 1000)],
			[new QuoteChange(100.51m, 800)]);
		
		result.AssertEqual(100.50m);
	}

	[TestMethod]
	public void Level_Constructor_NullLevel_ThrowsArgumentNullException()
	{
		// Act & Assert
		ThrowsExactly<ArgumentNullException>(() => 
			new LevelQuotingBehavior(null, false));
	}

	[TestMethod]
	public void Level_CalculateBestPrice_NullPriceStep_UsesDefaultPip()
	{
		// Arrange
		var (mdProvider, _, _, _, _, _, _, _) = CreateContext();
		var securityWithoutPriceStep = new Security { Id = "TEST", PriceStep = null };
		var level = new Range<int>(1, 3);
		IQuotingBehavior behavior = new LevelQuotingBehavior(level, true);
		var bids = new[]
		{
			new QuoteChange(100.50m, 1000),
			new QuoteChange(100.49m, 500)
		};
		
		// Act
		var result = behavior.CalculateBestPrice(securityWithoutPriceStep, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, _lastTradePrice, _lastTradeVolume, 1, bids, []);

		result.AssertEqual(100.48m);
	}

	[TestMethod]
	public void TheorPrice_Constructor_NullTheorPriceOffset_ThrowsArgumentNullException()
	{
		// Act & Assert
		ThrowsExactly<ArgumentNullException>(() => 
			new TheorPriceQuotingBehavior(null));
	}

	[TestMethod]
	public void AllBehaviors_EmptyQuote()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		var emptyBids = Array.Empty<QuoteChange>();
		var emptyAsks = Array.Empty<QuoteChange>();

		var behaviors = new IQuotingBehavior[]
		{
			new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m)),
			new BestByPriceQuotingBehavior(new Unit(0.01m)),
			new LimitQuotingBehavior(99.75m),
			new BestByVolumeQuotingBehavior(new Unit(500m)),
			new LevelQuotingBehavior(new Range<int>(0, 1), false),
			new LastTradeQuotingBehavior(new Unit(0.01m))
		};

		foreach (IQuotingBehavior behavior in behaviors)
		{
			// Act
			var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
				null, null, _lastTradePrice, _lastTradeVolume, 1, emptyBids, emptyAsks);
			
			// Assert - Should handle gracefully without throwing
			// Most should return lastTradePrice or null, LimitQuotingBehavior should return limit price
			if (behavior is LimitQuotingBehavior)
			{
				result.AssertEqual(99.75m);
			}
			else if (behavior is MarketQuotingBehavior)
			{
				result.AssertEqual((decimal)(_lastTradePrice + new Unit(0.01m)));
			}
			else
			{
				result.AssertEqual(_lastTradePrice);
			}
		}
	}

	[TestMethod]
	public void AllBehaviors_NullInputs()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		var behaviors = new IQuotingBehavior[]
		{
			new MarketQuotingBehavior(new Unit(0.01m), new Unit(0.01m)),
			new BestByPriceQuotingBehavior(new Unit(0.01m)),
			new LimitQuotingBehavior(100.50m),
			new BestByVolumeQuotingBehavior(new Unit(500m)),
			new LevelQuotingBehavior(new Range<int>(0, 1), false),
			new LastTradeQuotingBehavior(new Unit(0.01m))
		};

		foreach (IQuotingBehavior behavior in behaviors)
		{
			// Act - Test with all null prices
			var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
				null, null, null, null, 1, [], []);
			
			// Assert - Should handle gracefully
			if (behavior is LimitQuotingBehavior)
			{
				result.AssertEqual(100.50m); // Always returns limit price
			}
			else
			{
				result.AssertNull(); // Others should return null when no price data available
			}
		}
	}

	[TestMethod]
	public void ProcessQuoting_NoMarketData_ReturnsNone()
	{
		// Arrange
		var (_, _, behavior, _, _, _, _, engine) = CreateContext();
		behavior.Setup(b => b.CalculateBestPrice(
			It.IsAny<Security>(), It.IsAny<IMarketDataProvider>(), It.IsAny<Sides>(),
			It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<long>(),
			It.IsAny<QuoteChange[]>(), It.IsAny<QuoteChange[]>()))
			.Returns((decimal?)null);

		var input = new QuotingInput
		{
			CurrentTime = DateTime.UtcNow,
			Position = 0,
			IsTradingAllowed = true,
			IsCancellationAllowed = true
		};

		// Act
		var result = engine.ProcessQuoting(input);

		// Assert
		result.ActionType.AssertEqual(QuotingActionType.None);
		result.Reason.AssertEqual("No market data available");
	}

	[TestMethod]
	public void ProcessQuoting_NoCurrentOrder_ReturnsRegister()
	{
		// Arrange
		var (_, _, behavior, _, _, _, _, engine) = CreateContext();
		behavior.Setup(b => b.CalculateBestPrice(
			It.IsAny<Security>(), It.IsAny<IMarketDataProvider>(), It.IsAny<Sides>(),
			It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<long>(),
			It.IsAny<QuoteChange[]>(), It.IsAny<QuoteChange[]>()))
			.Returns(100m);

		behavior.Setup(b => b.NeedQuoting(
			It.IsAny<Security>(), It.IsAny<IMarketDataProvider>(), It.IsAny<DateTime>(),
			It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal>(), It.IsAny<decimal?>()))
			.Returns(100m);

		var input = new QuotingInput
		{
			CurrentTime = DateTime.UtcNow,
			Position = 0,
			BestBidPrice = 99m,
			BestAskPrice = 101m,
			CurrentOrder = null,
			IsTradingAllowed = true,
			IsCancellationAllowed = true
		};

		// Act
		var result = engine.ProcessQuoting(input);

		// Assert
		result.ActionType.AssertEqual(QuotingActionType.Register);
		result.Price.AssertEqual(100m);
		result.Volume.AssertEqual(50m); // max order volume
		result.OrderType.AssertEqual(OrderTypes.Limit);
	}

	[TestMethod]
	public void ProcessQuoting_CurrentOrderNeedsUpdate_ReturnsCancel()
	{
		// Arrange
		var (_, _, behavior, _, _, _, _, engine) = CreateContext();
		behavior.Setup(b => b.CalculateBestPrice(
			It.IsAny<Security>(), It.IsAny<IMarketDataProvider>(), It.IsAny<Sides>(),
			It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<long>(),
			It.IsAny<QuoteChange[]>(), It.IsAny<QuoteChange[]>()))
			.Returns(102m);

		behavior.Setup(b => b.NeedQuoting(
			It.IsAny<Security>(), It.IsAny<IMarketDataProvider>(), It.IsAny<DateTime>(),
			It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal>(), It.IsAny<decimal?>()))
			.Returns(102m); // Different price

		var input = new QuotingInput
		{
			CurrentTime = DateTime.UtcNow,
			Position = 0,
			BestBidPrice = 101m,
			BestAskPrice = 103m,
			CurrentOrder = new()
			{
				Price = 100m, // Different from new price
				Volume = 50m,
				Side = Sides.Buy,
				Type = OrderTypes.Limit,
				IsPending = false
			},
			IsTradingAllowed = true,
			IsCancellationAllowed = true
		};

		// Act
		var result = engine.ProcessQuoting(input);

		// Assert
		result.ActionType.AssertEqual(QuotingActionType.Cancel);
		StringAssert.Contains(result.Reason, "Price/volume change needed");
	}

	[TestMethod]
	public void ProcessQuoting_TradingNotAllowed_ReturnsNone()
	{
		// Arrange
		var (_, _, behavior, _, _, _, _, engine) = CreateContext();
		behavior.Setup(b => b.CalculateBestPrice(
			It.IsAny<Security>(), It.IsAny<IMarketDataProvider>(), It.IsAny<Sides>(),
			It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<long>(),
			It.IsAny<QuoteChange[]>(), It.IsAny<QuoteChange[]>()))
			.Returns(100m);

		behavior.Setup(b => b.NeedQuoting(
			It.IsAny<Security>(), It.IsAny<IMarketDataProvider>(), It.IsAny<DateTime>(),
			It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal>(), It.IsAny<decimal?>()))
			.Returns(100m);

		var input = new QuotingInput
		{
			CurrentTime = DateTime.UtcNow,
			Position = 0,
			BestBidPrice = 99m,
			BestAskPrice = 101m,
			CurrentOrder = null,
			IsTradingAllowed = false, // Trading not allowed
			IsCancellationAllowed = true
		};

		// Act
		var result = engine.ProcessQuoting(input);

		// Assert
		result.ActionType.AssertEqual(QuotingActionType.None);
		result.Reason.AssertEqual("Trading not allowed");
	}

	[TestMethod]
	public void ProcessQuoting_TargetVolumeReached_ReturnsFinish()
	{
		// Arrange
		var (_, _, _, _, _, _, _, engine) = CreateContext();
		var input = new QuotingInput
		{
			CurrentTime = DateTime.UtcNow,
			Position = 100m, // Position equals quoting volume for Buy side
			BestBidPrice = 99m,
			BestAskPrice = 101m,
			IsTradingAllowed = true,
			IsCancellationAllowed = true
		};

		// Act
		var result = engine.ProcessQuoting(input);

		// Assert
		result.ActionType.AssertEqual(QuotingActionType.Finish);
		result.IsSuccess.AssertTrue();
		result.Reason.AssertEqual("Target volume reached");
	}

	[TestMethod]
	public void ProcessQuoting_Timeout_ReturnsFinish()
	{
		// Arrange
		var (mdProvider, _, behavior, security, portfolio, _, _, _) = CreateContext();
		var timeoutEngine = new QuotingEngine(
			behavior.Object,
			security,
			portfolio,
			Sides.Buy,
			100m,
			50m,
			TimeSpan.FromSeconds(1), // Short timeout
			mdProvider.Object,
			DateTime.UtcNow.AddSeconds(-2) // Started 2 seconds ago
		);

		var input = new QuotingInput
		{
			CurrentTime = DateTime.UtcNow,
			Position = 0,
			BestBidPrice = 99m,
			BestAskPrice = 101m,
			IsTradingAllowed = true,
			IsCancellationAllowed = true
		};

		// Act
		var result = timeoutEngine.ProcessQuoting(input);

		// Assert
		result.ActionType.AssertEqual(QuotingActionType.Finish);
		result.IsSuccess.AssertFalse();
		result.Reason.AssertEqual("Timeout reached");
	}

	[TestMethod]
	public void ProcessQuoting_OrderPending_ReturnsNone()
	{
		// Arrange
		var (_, _, _, _, _, _, _, engine) = CreateContext();
		var input = new QuotingInput
		{
			CurrentTime = DateTime.UtcNow,
			Position = 0,
			BestBidPrice = 99m,
			BestAskPrice = 101m,
			CurrentOrder = new()
			{
				Price = 100m,
				Volume = 50m,
				Side = Sides.Buy,
				Type = OrderTypes.Limit,
				IsPending = true // Order is pending
			},
			IsTradingAllowed = true,
			IsCancellationAllowed = true
		};

		// Act
		var result = engine.ProcessQuoting(input);

		// Assert
		result.ActionType.AssertEqual(QuotingActionType.None);
		result.Reason.AssertEqual("Order is pending");
	}

	[TestMethod]
	public void ProcessQuoting_CurrentOrderOptimal_ReturnsNone()
	{
		// Arrange
		var (_, _, behavior, _, _, _, _, engine) = CreateContext();
		behavior.Setup(b => b.CalculateBestPrice(
			It.IsAny<Security>(), It.IsAny<IMarketDataProvider>(), It.IsAny<Sides>(),
			It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<long>(),
			It.IsAny<QuoteChange[]>(), It.IsAny<QuoteChange[]>()))
			.Returns(100m);

		behavior.Setup(b => b.NeedQuoting(
			It.IsAny<Security>(), It.IsAny<IMarketDataProvider>(), It.IsAny<DateTime>(),
			It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal>(), It.IsAny<decimal?>()))
			.Returns((decimal?)null); // No quoting needed

		var input = new QuotingInput
		{
			CurrentTime = DateTime.UtcNow,
			Position = 0,
			BestBidPrice = 99m,
			BestAskPrice = 101m,
			CurrentOrder = new()
			{
				Price = 100m,
				Volume = 50m,
				Side = Sides.Buy,
				Type = OrderTypes.Limit,
				IsPending = false
			},
			IsTradingAllowed = true,
			IsCancellationAllowed = true
		};

		// Act
		var result = engine.ProcessQuoting(input);

		// Assert
		result.ActionType.AssertEqual(QuotingActionType.None);
		result.Reason.AssertEqual("No quoting needed");
	}

	[TestMethod]
	public void ProcessOrderResult_Success_ContinuesProcessing()
	{
		// Arrange
		var (_, _, behavior, _, _, _, _, engine) = CreateContext();
		behavior.Setup(b => b.CalculateBestPrice(
			It.IsAny<Security>(), It.IsAny<IMarketDataProvider>(), It.IsAny<Sides>(),
			It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<long>(),
			It.IsAny<QuoteChange[]>(), It.IsAny<QuoteChange[]>()))
			.Returns((decimal?)null); // No market data

		var input = new QuotingInput
		{
			CurrentTime = DateTime.UtcNow,
			Position = 0,
			IsTradingAllowed = true,
			IsCancellationAllowed = true
		};

		// Act
		var result = engine.ProcessOrderResult(true, input);

		// Assert
		result.ActionType.AssertEqual(QuotingActionType.None);
		result.Reason.AssertEqual("No market data available");
	}

	[TestMethod]
	public void ProcessTrade_ContinuesProcessing()
	{
		// Arrange
		var (_, _, behavior, _, _, _, _, engine) = CreateContext();
		behavior.Setup(b => b.CalculateBestPrice(
			It.IsAny<Security>(), It.IsAny<IMarketDataProvider>(), It.IsAny<Sides>(),
			It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<long>(),
			It.IsAny<QuoteChange[]>(), It.IsAny<QuoteChange[]>()))
			.Returns((decimal?)null);

		var input = new QuotingInput
		{
			CurrentTime = DateTime.UtcNow,
			Position = 10m, // Position after trade
			IsTradingAllowed = true,
			IsCancellationAllowed = true
		};

		// Act
		var result = engine.ProcessTrade(10m, input);

		// Assert
		result.ActionType.AssertEqual(QuotingActionType.None);
	}

	[TestMethod]
	public void GetLeftVolume_BuySide_CalculatesCorrectly()
	{
		// Arrange
		var (_, _, _, _, _, _, _, engine) = CreateContext();
		var position = 30m;

		// Act
		var leftVolume = engine.GetLeftVolume(position);

		// Assert
		leftVolume.AssertEqual(70m); // 100 - 30 = 70
	}

	[TestMethod]
	public void GetLeftVolume_SellSide_CalculatesCorrectly()
	{
		// Arrange
		var (mdProvider, _, behavior, security, portfolio, _, _, _) = CreateContext();
		var sellEngine = new QuotingEngine(
			behavior.Object,
			security,
			portfolio,
			Sides.Sell, // Sell side
			100m,
			50m,
			TimeSpan.FromMinutes(5),
			mdProvider.Object,
			DateTime.UtcNow
		);
		var position = -30m; // Negative position for sell

		// Act
		var leftVolume = sellEngine.GetLeftVolume(position);

		// Assert
		leftVolume.AssertEqual(70m); // 100 - (-30 * -1) = 70
	}

	[TestMethod]
	public void GetLeftVolume_ExcessPosition_ReturnsZero()
	{
		// Arrange
		var (_, _, _, _, _, _, _, engine) = CreateContext();
		var position = 150m; // More than quoting volume

		// Act
		var leftVolume = engine.GetLeftVolume(position);

		// Assert
		leftVolume.AssertEqual(0m);
	}

	[TestMethod]
	public void IsTimeOut_WithinTimeout_ReturnsFalse()
	{
		// Arrange
		var (_, _, _, _, _, _, _, engine) = CreateContext();
		var currentTime = DateTime.UtcNow.AddMinutes(2); // 2 minutes after start

		// Act
		var isTimeout = engine.IsTimeOut(currentTime);

		// Assert
		isTimeout.AssertEqual(false);
	}

	[TestMethod]
	public void IsTimeOut_ExceedsTimeout_ReturnsTrue()
	{
		// Arrange
		var (_, _, _, _, _, _, _, engine) = CreateContext();
		var currentTime = DateTime.UtcNow.AddMinutes(10); // 10 minutes after start (timeout is 5 minutes)

		// Act
		var isTimeout = engine.IsTimeOut(currentTime);

		// Assert
		isTimeout.AssertEqual(true);
	}

	[TestMethod]
	public void IsTimeOut_AtTimeoutBoundary_ReturnsTrue()
	{
		var (mdProvider, _, behavior, security, portfolio, _, _, _) = CreateContext();
		var startTime = DateTime.UtcNow;
		var engine = new QuotingEngine(
			behavior.Object,
			security,
			portfolio,
			Sides.Buy,
			100m,
			50m,
			TimeSpan.FromMinutes(5),
			mdProvider.Object,
			startTime);

		engine.IsTimeOut(startTime.AddMinutes(5)).AssertTrue();
	}

	[TestMethod]
	public void IsTimeOut_NoTimeout_ReturnsFalse()
	{
		// Arrange
		var (mdProvider, _, behavior, security, portfolio, _, _, _) = CreateContext();
		var noTimeoutEngine = new QuotingEngine(
			behavior.Object,
			security,
			portfolio,
			Sides.Buy,
			100m,
			50m,
			TimeSpan.Zero, // No timeout
			mdProvider.Object,
			DateTime.UtcNow
		);
		var currentTime = DateTime.UtcNow.AddHours(10); // Much later

		// Act
		var isTimeout = noTimeoutEngine.IsTimeOut(currentTime);

		// Assert
		isTimeout.AssertEqual(false);
	}

	#region VWAP Tests

	[TestMethod]
	public void VWAP_CalculateBestPrice_AccumulatesVWAP()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new VWAPQuotingBehavior(new Unit(0.01m));

		// Act - First trade: price 100, volume 50
		var result1 = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100m, 50m, 1, [], []);

		// Second trade: price 102, volume 50
		var result2 = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 102m, 50m, 2, [], []);

		// Assert
		result1.AssertEqual(100m); // VWAP = 100*50/50 = 100
		result2.AssertEqual(101m); // VWAP = (100*50 + 102*50) / 100 = 10100/100 = 101
	}

	[TestMethod]
	public void VWAP_CalculateBestPrice_NoTradeData_ReturnsNull()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new VWAPQuotingBehavior(new Unit(0.01m));

		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, null, null, 1, [], []);

		// Assert
		result.AssertNull();
	}

	[TestMethod]
	public void VWAP_CalculateBestPrice_OnlyPrice_NoVolume_ReturnsCachedVWAP()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new VWAPQuotingBehavior(new Unit(0.01m));

		// First accumulate some data
		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100m, 50m, 1, [], []);

		// Act - Price provided but no volume
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 102m, null, 2, [], []);

		// Assert - Returns cached VWAP since we can't accumulate without volume
		result.AssertEqual(100m);
	}

	[TestMethod]
	public void VWAP_NeedQuoting_NoBestPrice_ReturnsNull()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new VWAPQuotingBehavior(new Unit(0.01m));

		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.50m, 1000, 1000, null);

		// Assert
		result.AssertNull();
	}

	[TestMethod]
	public void VWAP_NeedQuoting_NoCurrentPrice_ReturnsBestPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new VWAPQuotingBehavior(new Unit(0.01m));

		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, null, 1000, 1000, 100.50m);

		// Assert
		result.AssertEqual(100.50m);
	}

	[TestMethod]
	public void VWAP_NeedQuoting_PriceDifferenceExceedsOffset_ReturnsBestPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new VWAPQuotingBehavior(new Unit(0.01m));

		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.50m, 1000, 1000, 100.52m);

		// Assert
		result.AssertEqual(100.52m);
	}

	[TestMethod]
	public void VWAP_NeedQuoting_VolumeChanged_ReturnsBestPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new VWAPQuotingBehavior(new Unit(0.01m));

		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.50m, 1000, 1500, 100.50m);

		// Assert
		result.AssertEqual(100.50m);
	}

	[TestMethod]
	public void VWAP_NeedQuoting_NoChangeNeeded_ReturnsNull()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new VWAPQuotingBehavior(new Unit(0.01m));

		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.50m, 1000, 1000, 100.50m);

		// Assert
		result.AssertNull();
	}

	[TestMethod]
	public void VWAP_Constructor_NullOffset_CreatesDefaultUnit()
	{
		// Arrange & Act
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new VWAPQuotingBehavior(null);

		// Assert - Should not throw
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100m, 50m, 1, [], []);

		result.AssertEqual(100m);
	}

	// QuotingProcessor keeps the last trade in a field and rebuilds the input snapshot on every
	// trigger, so the same trade reaches CalculateBestPrice repeatedly and must be weighted once.
	[TestMethod]
	public void VWAP_CalculateBestPrice_SameTradeRepeated_DoesNotDiluteNextTrade()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new VWAPQuotingBehavior(new Unit(0.01m));

		// Act - one trade, the same trade replayed by another trigger, then a genuinely new trade
		var first = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100m, 50m, 1, [], []);

		var repeated = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100m, 50m, 1, [], []);

		var afterNew = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 102m, 50m, 2, [], []);

		// Assert
		first.AssertEqual(100m);
		repeated.AssertEqual(100m); // the replay adds no weight
		afterNew.AssertEqual(101m); // (100*50 + 102*50) / 100 - the replay must not dilute this
	}

	// A trade replayed between two new ones must not gain a second share of the weighting.
	[TestMethod]
	public void VWAP_CalculateBestPrice_RepeatBetweenNewTrades_CountsOnce()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new VWAPQuotingBehavior(new Unit(0.01m));

		// Act - new, new, the second one replayed, new
		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100m, 50m, 1, [], []);

		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 104m, 50m, 2, [], []);

		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 104m, 50m, 2, [], []);

		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 120m, 50m, 3, [], []);

		// Assert - three trades of equal volume: (100 + 104 + 120) / 3
		result.AssertEqual(108m);
	}

	// The processor never fills LastTradeVolume, so a replayed trade commonly arrives without one
	// and must leave the running average exactly where it was.
	[TestMethod]
	public void VWAP_CalculateBestPrice_RepeatWithoutVolume_DoesNotMoveAverage()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new VWAPQuotingBehavior(new Unit(0.01m));

		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100m, 50m, 1, [], []);

		// Act - the same price replayed twice with no volume, then a genuinely new trade
		var firstRepeat = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100m, null, 1, [], []);

		var secondRepeat = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100m, null, 1, [], []);

		var afterNew = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 102m, 50m, 2, [], []);

		// Assert
		firstRepeat.AssertEqual(100m);
		secondRepeat.AssertEqual(100m);
		afterNew.AssertEqual(101m); // (100*50 + 102*50) / 100
	}

	#endregion

	#region TWAP Tests

	[TestMethod]
	public void TWAP_CalculateBestPrice_AveragesPrices()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new TWAPQuotingBehavior(TimeSpan.FromSeconds(1));

		// Act - Add multiple prices
		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100m, 50m, 1, [], []);

		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 102m, 50m, 2, [], []);

		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 104m, 50m, 3, [], []);

		// Assert - Average of 100, 102, 104 = 102
		result.AssertEqual(102m);
	}

	[TestMethod]
	public void TWAP_CalculateBestPrice_NoTradeData_ReturnsNull()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new TWAPQuotingBehavior(TimeSpan.FromSeconds(1));

		// Act
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, null, null, 1, [], []);

		// Assert
		result.AssertNull();
	}

	[TestMethod]
	public void TWAP_CalculateBestPrice_BufferSize_LimitsHistory()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new TWAPQuotingBehavior(TimeSpan.FromSeconds(1), priceBufferSize: 3);

		// Act - Add 4 prices (buffer size is 3)
		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, 100m, 50m, 1, [], []);
		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, 102m, 50m, 2, [], []);
		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, 104m, 50m, 3, [], []);
		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy, 100.50m, 100.51m, 106m, 50m, 4, [], []);

		// Assert - Only last 3 prices: 102, 104, 106 -> average = 104
		result.AssertEqual(104m);
	}

	[TestMethod]
	public void TWAP_NeedQuoting_BeforeInterval_ReturnsNull()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new TWAPQuotingBehavior(TimeSpan.FromSeconds(10));
		var startTime = DateTime.UtcNow;

		// First call to set _lastOrderTime
		behavior.NeedQuoting(security, mdProvider.Object, startTime, null, 0, 1000, 100.50m);

		// Act - Call again within interval
		var result = behavior.NeedQuoting(security, mdProvider.Object, startTime.AddSeconds(5), 100.50m, 1000, 1000, 100.51m);

		// Assert - Should return null because interval not passed
		result.AssertNull();
	}

	[TestMethod]
	public void TWAP_NeedQuoting_AfterInterval_ReturnsBestPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new TWAPQuotingBehavior(TimeSpan.FromSeconds(10));
		var startTime = DateTime.UtcNow;

		// First call to set _lastOrderTime
		behavior.NeedQuoting(security, mdProvider.Object, startTime, null, 0, 1000, 100.50m);

		// Act - Call after interval passed
		var result = behavior.NeedQuoting(security, mdProvider.Object, startTime.AddSeconds(15), 100.50m, 1000, 1000, 100.51m);

		// Assert - Should return best price because interval passed and price differs
		result.AssertEqual(100.51m);
	}

	[TestMethod]
	public void TWAP_NeedQuoting_NoBestPrice_ReturnsNull()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new TWAPQuotingBehavior(TimeSpan.FromSeconds(1));

		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, 100.50m, 1000, 1000, null);

		// Assert
		result.AssertNull();
	}

	[TestMethod]
	public void TWAP_NeedQuoting_NoCurrentOrder_ReturnsBestPrice()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new TWAPQuotingBehavior(TimeSpan.FromSeconds(1));

		// Act
		var result = behavior.NeedQuoting(security, mdProvider.Object, DateTime.UtcNow, null, 0, 1000, 100.50m);

		// Assert
		result.AssertEqual(100.50m);
	}

	[TestMethod]
	public void TWAP_Constructor_ZeroInterval_ThrowsArgumentOutOfRangeException()
	{
		// Act & Assert
		ThrowsExactly<ArgumentOutOfRangeException>(() =>
			new TWAPQuotingBehavior(TimeSpan.Zero));
	}

	[TestMethod]
	public void TWAP_Constructor_NegativeInterval_ThrowsArgumentOutOfRangeException()
	{
		// Act & Assert
		ThrowsExactly<ArgumentOutOfRangeException>(() =>
			new TWAPQuotingBehavior(TimeSpan.FromSeconds(-1)));
	}

	// QuotingProcessor keeps the last trade in a field and rebuilds the input snapshot on every
	// trigger, so a replayed trade must not take a slot in the averaging window.
	[TestMethod]
	public void TWAP_CalculateBestPrice_SameTradeRepeated_DoesNotMoveAverage()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new TWAPQuotingBehavior(TimeSpan.FromSeconds(1), priceBufferSize: 2);

		// Act - two trades fill the window, then the second one is replayed
		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100m, 50m, 1, [], []);

		var beforeRepeat = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 102m, 50m, 2, [], []);

		var afterRepeat = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 102m, 50m, 2, [], []);

		// Assert - the replay must not evict 100 from the window
		beforeRepeat.AssertEqual(101m);
		afterRepeat.AssertEqual(101m);
	}

	// A trade replayed between two new ones must not gain a second share of the average.
	[TestMethod]
	public void TWAP_CalculateBestPrice_RepeatBetweenNewTrades_CountsOnce()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new TWAPQuotingBehavior(TimeSpan.FromSeconds(1));

		// Act - new, new, the second one replayed, new
		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 100m, 50m, 1, [], []);

		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 104m, 50m, 2, [], []);

		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 104m, 50m, 2, [], []);

		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 120m, 50m, 3, [], []);

		// Assert - three trades: (100 + 104 + 120) / 3
		result.AssertEqual(108m);
	}

	// A price that returns to an earlier value after moving away is a new trade, not a replay,
	// so it must still be averaged in.
	[TestMethod]
	public void TWAP_CalculateBestPrice_PriceReturnsToEarlierValue_CountsAsNewTrade()
	{
		// Arrange
		var (mdProvider, _, _, security, _, _, _, _) = CreateContext();
		IQuotingBehavior behavior = new TWAPQuotingBehavior(TimeSpan.FromSeconds(1));

		// Act - the price moves away and comes back
		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 99m, 50m, 1, [], []);

		behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 108m, 50m, 2, [], []);

		var result = behavior.CalculateBestPrice(security, mdProvider.Object, Sides.Buy,
			100.50m, 100.51m, 99m, 50m, 3, [], []);

		// Assert - three trades: (99 + 108 + 99) / 3
		result.AssertEqual(102m);
	}

	#endregion
}
