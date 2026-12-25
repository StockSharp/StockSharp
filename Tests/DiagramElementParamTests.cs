namespace StockSharp.Tests;

using System.ComponentModel.DataAnnotations;

using StockSharp.Diagram;
using StockSharp.Diagram.Elements;
using StockSharp.Localization;

[TestClass]
public class DiagramElementParamTests : BaseTestClass
{
	[TestMethod]
	[DoNotParallelize]
	public void FullFillOutputIsDistinctFromCompletionForBothOrderActions()
	{
		var language = LocalizedStrings.ActiveLanguage;
		try
		{
			LocalizedStrings.ActiveLanguage = LocalizedStrings.EnCode;
			using var register = new OrderRegisterDiagramElement();
			using var replace = new OrderReplaceDiagramElement();
			foreach (var element in new OrderBaseDiagramElement[] { register, replace })
			{
				var filled = element.OutputSockets.Single(s => s.Id == "Matched");
				AreEqual("Fully filled", filled.Name);
				AreEqual(DiagramSocketType.Order, filled.Type);
				AreNotEqual(filled.Name, element.OutputSockets.Single(s => s.Id == "Finished").Name);
			}
		}
		finally
		{
			LocalizedStrings.ActiveLanguage = language;
		}
	}

	[TestMethod]
	[DoNotParallelize]
	public async Task SocketTypeNamesFollowLanguageWithoutRewritingSavedLabels()
	{
		const string code = "q8";
		var previous = LocalizedStrings.ActiveLanguage;
		try
		{
			LocalizedStrings.ActiveLanguage = LocalizedStrings.EnCode;
			var type = DiagramSocketType.Candle;
			var copy = type.Clone();
			var before = await type.SaveAsync(CancellationToken);
			AreEqual(LocalizedStrings.Candles, type.Name);

			LocalizedStrings.AddLanguage(code, new Dictionary<string, string>
			{
				{ LocalizedStrings.CultureCodeKey, "en-US" },
				{ LocalizedStrings.CandlesKey, "Q candles" },
				{ LocalizedStrings.SecurityKey, "Q instrument" },
				{ LocalizedStrings.IndicatorValueKey, "Q indicator" },
			});
			LocalizedStrings.ActiveLanguage = code;
			AreEqual("Q candles", LocalizedStrings.Candles);
			AreEqual(LocalizedStrings.Candles, type.Name);
			AreEqual(type.Name, copy.Name);
			AreEqual(LocalizedStrings.Security, DiagramSocketType.Security.ToString());
			AreEqual(LocalizedStrings.IndicatorValue, DiagramSocketType.IndicatorValue.Name);
			AreEqual(before.GetValue<string>("Name"), (await type.SaveAsync(CancellationToken)).GetValue<string>("Name"));

			before.Set("Name", "My candle type");
			await copy.LoadAsync(before, CancellationToken);
			LocalizedStrings.ActiveLanguage = LocalizedStrings.EnCode;
			AreEqual("My candle type", copy.Name);
			AreEqual(LocalizedStrings.Candles, type.Name);
		}
		finally
		{
			LocalizedStrings.ActiveLanguage = previous;
			LocalizedStrings.RemoveLanguage(code);
		}
	}

	[TestMethod]
	[DoNotParallelize]
	public async Task TradeSeriesKeepsCustomTitlesButTranslatesAutomaticTitlesAcrossSaveAndLoad()
	{
		const string code = "q7";
		var previous = LocalizedStrings.ActiveLanguage;
		try
		{
			LocalizedStrings.ActiveLanguage = LocalizedStrings.EnCode;
			var original = LocalizedStrings.StrategyTrades;
			using var auto = new StrategyTradesDiagramElement();
			using var manual = new StrategyTradesDiagramElement();
			manual.Parameters.Single(p => p.Name == "ElementName").Value = "Fills";
			var saved = new SettingsStorage();
			var named = new SettingsStorage();
			await auto.SaveAsync(saved, CancellationToken);
			await manual.SaveAsync(named, CancellationToken);
			LocalizedStrings.AddLanguage(code, new Dictionary<string, string>
			{
				{ LocalizedStrings.CultureCodeKey, "en-US" },
				{ LocalizedStrings.StrategyTradesKey, "Q trades" },
			});
			LocalizedStrings.ActiveLanguage = code;

			using var loaded = new StrategyTradesDiagramElement();
			await loaded.LoadAsync(saved, CancellationToken);
			loaded.Name.AssertEqual("Q trades");
			loaded.CanAutoName.AssertTrue();
			auto.Name.AssertEqual(loaded.Name);

			using var custom = new StrategyTradesDiagramElement();
			await custom.LoadAsync(named, CancellationToken);
			custom.Name.AssertEqual("Fills");
			LocalizedStrings.ActiveLanguage = LocalizedStrings.EnCode;
			loaded.Name.AssertEqual(original);
			custom.Name.AssertEqual("Fills");
		}
		finally
		{
			LocalizedStrings.ActiveLanguage = previous;
			LocalizedStrings.RemoveLanguage(code);
		}
	}

	[TestMethod]
	[DoNotParallelize]
	public async Task DelayCaptionShowsTheEffectiveCountAndKeepsManualNames()
	{
		const string code = "q9";
		var previous = LocalizedStrings.ActiveLanguage;
		try
		{
			LocalizedStrings.ActiveLanguage = LocalizedStrings.EnCode;
			using var delay = new DelayDiagramElement();
			AreEqual($"{LocalizedStrings.Delay} (3)", delay.Name);
			delay.N = 2;
			AreEqual($"{LocalizedStrings.Delay} (2)", delay.Name);
			var settings = await delay.SaveAsync(CancellationToken);
			delay.Parameters.Single(p => p.Name == "ElementName").Value = "Confirm";
			delay.N = 1;

			LocalizedStrings.AddLanguage(code, new Dictionary<string, string>
			{
				{ LocalizedStrings.CultureCodeKey, "en-US" },
				{ LocalizedStrings.DelayKey, "Wait" },
			});
			LocalizedStrings.ActiveLanguage = code;

			using var restored = new DelayDiagramElement();
			await restored.LoadAsync(settings, CancellationToken);
			AreEqual("Wait (2)", restored.Name);
			AreEqual("Confirm", delay.Name);
			LocalizedStrings.ActiveLanguage = LocalizedStrings.EnCode;
			AreEqual($"{LocalizedStrings.Delay} (2)", restored.Name);
			AreEqual("Confirm", delay.Name);
		}
		finally
		{
			LocalizedStrings.ActiveLanguage = previous;
			LocalizedStrings.RemoveLanguage(code);
		}
	}

	[TestMethod]
	public void EditingAnIndicatorPreservesBindingsAndDoesNotShareThePickerWithAnotherElement()
	{
		using var type = new IndicatorType(typeof(SimpleMovingAverage));
		using var element = new IndicatorDiagramElement { Type = type };
		using var sibling = new IndicatorDiagramElement();
		var length = element.Parameters.Single(p => p.Name == nameof(SimpleMovingAverage.Length));
		length.Value = 10;
		length.PropertyChanged += (_, _) =>
		{
			sibling.Type = type;
			sibling.Parameters.Single(p => p.Name == nameof(SimpleMovingAverage.Length)).Value = 80;
		};

		var edited = new SimpleMovingAverage { Length = 29 };
		element.ApplyIndicatorSettings(type, edited);
		AreSame(length, element.Parameters.Single(p => p.Name == length.Name));
		AreEqual(29, ((SimpleMovingAverage)element.Indicator).Length);
		AreEqual(80, ((SimpleMovingAverage)sibling.Indicator).Length);
		AreNotSame(sibling.Indicator, element.Indicator);
		AreEqual(29, edited.Length);
	}

	[TestMethod]
	public void PickerAppliesNestedIndicatorSettingsWhenChangingType()
	{
		using var type = new IndicatorType(typeof(RelativeVigorIndex));
		using var element = new IndicatorDiagramElement();
		var edited = new RelativeVigorIndex();
		edited.Average.Length = 7;
		edited.Signal.Length = 9;
		element.ApplyIndicatorSettings(type, edited);
		var actual = (RelativeVigorIndex)element.Indicator;
		AreEqual(7, actual.Average.Length);
		AreEqual(9, actual.Signal.Length);
		AreNotSame(edited, actual);
	}

	[TestMethod]
	public void WorkingHoursIdentifyTheTimeZoneOfBothBounds()
	{
		using var hours = new TimeCheckDiagramElement();
		string Caption(string name) => hours.Parameters.Single(param => param.Name == name).Attributes.OfType<DisplayAttribute>().Single().GetName();
		AreEqual($"{LocalizedStrings.From} (UTC)", Caption(nameof(hours.TimeBegin)));
		AreEqual($"{LocalizedStrings.Until} (UTC)", Caption(nameof(hours.TimeEnd)));
	}

	[TestMethod]
	public void PositionSettingsFollowTheExecutionAlgorithmWithoutLosingTheirValues()
	{
		using var modify = new PositionModifyElement();
		var changes = 0;
		modify.PropertiesChanged += () => changes++;

		void check(bool part, bool interval)
		{
			var properties = System.ComponentModel.TypeDescriptor.GetProperties(modify);
			AreEqual(part, properties[nameof(modify.VolumePart)].IsBrowsable, modify.Algorithm.ToString());
			AreEqual(interval, properties[nameof(modify.TimeInterval)].IsBrowsable, modify.Algorithm.ToString());
		}

		check(false, false);
		modify.Algorithm = PositionModifyAlgorithms.TWAP;
		IsTrue(changes > 0);
		check(true, true);
		modify.TimeInterval = TimeSpan.FromSeconds(15);
		modify.VolumePart = new Unit(2);
		foreach (var algorithm in new[] { PositionModifyAlgorithms.VWAP, PositionModifyAlgorithms.Iceberg, PositionModifyAlgorithms.Quoting })
		{
			modify.Algorithm = algorithm;
			check(true, false);
		}

		modify.Algorithm = PositionModifyAlgorithms.MarketOrder;
		check(false, false);
		modify.Algorithm = PositionModifyAlgorithms.TWAP;
		check(true, true);
		AreEqual(TimeSpan.FromSeconds(15), modify.TimeInterval);
		AreEqual(2m, modify.VolumePart.Value);
	}

	[TestMethod]
	public void AComplexIndicatorsPartsExposeEditablePeriods()
	{
		using var type = new IndicatorType(typeof(RelativeVigorIndex));
		using var element = new IndicatorDiagramElement { Type = type };

		var properties = System.ComponentModel.TypeDescriptor.GetProperties(element);
		var averageLength = properties["Average.Length"];
		var signalLength = properties["Signal.Length"];
		IsNotNull(averageLength);
		IsNotNull(signalLength);
		IsFalse(averageLength.IsReadOnly);
		IsFalse(signalLength.IsReadOnly);

		averageLength.SetValue(element, 7);
		signalLength.SetValue(element, 9);
		var indicator = (RelativeVigorIndex)element.Indicator;
		AreEqual(7, indicator.Average.Length);
		AreEqual(9, indicator.Signal.Length);
		AreEqual(indicator.ToString(), element.Name);
	}

	/// <summary>
	/// The chart panel names its collections of chart elements and of axes in the interface's language: a property grid
	/// shows these names, and a Russian one showed "Candles" and "Chart axes".
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void ChartPanelNamesItsCollectionsInTheInterfacesLanguage()
	{
		const string code = "q3";

		var previous = LocalizedStrings.ActiveLanguage;

		try
		{
			LocalizedStrings.AddLanguage(code, new Dictionary<string, string>
			{
				{ LocalizedStrings.CultureCodeKey, "en-US" },
				{ LocalizedStrings.CandlesKey, "Q candles" },
				{ LocalizedStrings.IndicatorsKey, "Q indicators" },
				{ LocalizedStrings.OrdersKey, "Q orders" },
				{ LocalizedStrings.TradesKey, "Q trades" },
				{ LocalizedStrings.XAxisKey, "Q x" },
				{ LocalizedStrings.YAxisKey, "Q y" },
				{ LocalizedStrings.ChartAxesKey, "Q axes" },
			});

			LocalizedStrings.ActiveLanguage = code;

			var panel = new DummyChartDiagramElement();

			DisplayAttribute Display(string name)
				=> panel.Parameters.Single(param => param.Name == name).Attributes.OfType<DisplayAttribute>().Single();

			AreEqual("Q candles", Display("CandlesCollectionParam").Name);
			AreEqual("Q indicators", Display("IndicatorsCollectionParam").Name);
			AreEqual("Q orders", Display("OrdersCollectionParam").Name);
			AreEqual("Q trades", Display("TradesCollectionParam").Name);

			var xAxes = Display("XAxisCollectionParam");

			AreEqual("Q x", xAxes.Name);
			AreEqual("Q axes", xAxes.GroupName);
			AreEqual("Q y", Display("YAxisCollectionParam").Name);
		}
		finally
		{
			LocalizedStrings.ActiveLanguage = previous;
			LocalizedStrings.RemoveLanguage(code);
			LocalizedStrings.ResetCache();
		}
	}

	/// <summary>
	/// The parameters an indicator element takes from its indicator are named in the interface's language, as its own
	/// are: a Russian property grid showed the period of an SMA as "Length".
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void AnIndicatorsParametersAreNamedInTheInterfacesLanguage()
	{
		const string code = "q4";

		var previous = LocalizedStrings.ActiveLanguage;

		try
		{
			LocalizedStrings.AddLanguage(code, new Dictionary<string, string>
			{
				{ LocalizedStrings.CultureCodeKey, "en-US" },
				{ LocalizedStrings.PeriodKey, "Q period" },
			});

			LocalizedStrings.ActiveLanguage = code;

			using var type = new IndicatorType(typeof(SimpleMovingAverage));
			var element = new IndicatorDiagramElement { Type = type };

			var length = element.Parameters.Single(param => param.Name == nameof(SimpleMovingAverage.Length));

			AreEqual("Q period", length.Attributes.OfType<DisplayAttribute>().Single().Name);
		}
		finally
		{
			LocalizedStrings.ActiveLanguage = previous;
			LocalizedStrings.RemoveLanguage(code);
			LocalizedStrings.ResetCache();
		}
	}

	private sealed class AsyncSettings : IAsyncPersistable
	{
		public int Number { get; set; }

		Task IAsyncPersistable.LoadAsync(SettingsStorage storage, CancellationToken cancellationToken)
		{
			Number = storage.GetValue<int>(nameof(Number));
			return Task.CompletedTask;
		}

		Task IAsyncPersistable.SaveAsync(SettingsStorage storage, CancellationToken cancellationToken)
		{
			storage.Set(nameof(Number), Number);
			return Task.CompletedTask;
		}
	}

	private async Task<T> RoundTripAsync<T>(T value)
	{
		var source = new DiagramElementParam<T> { Name = "value", Value = value };
		var storage = new SettingsStorage();
		await source.SaveAsync(storage, CancellationToken);

		var loaded = new DiagramElementParam<T> { Name = "value" };
		await loaded.LoadAsync(storage, CancellationToken);

		return loaded.Value;
	}

	[TestMethod]
	public async Task ValueThatPersistsItself_RoundTrips()
	{
		var restored = await RoundTripAsync(new AsyncSettings { Number = 5 });

		restored.AssertNotNull();
		restored.Number.AssertEqual(5);
	}

	[TestMethod]
	public async Task PlainValue_RoundTrips()
		=> (await RoundTripAsync(42)).AssertEqual(42);
}
