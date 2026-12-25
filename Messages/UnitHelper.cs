namespace StockSharp.Messages;

using System.Globalization;

/// <summary>
/// Extension class for <see cref="Unit"/>.
/// </summary>
public static class UnitHelper
{
	/// <summary>
	/// Convert the <see cref="int"/> to percents.
	/// </summary>
	/// <param name="value"><see cref="int"/> value.</param>
	/// <returns>Percents.</returns>
	public static Unit Percents(this int value) => Percents((decimal)value);

	/// <summary>
	/// Convert the <see cref="long"/> to percents.
	/// </summary>
	/// <param name="value"><see cref="long"/> value.</param>
	/// <returns>Percents.</returns>
	public static Unit Percents(this long value) => Percents((decimal)value);

	/// <summary>
	/// Convert the <see cref="double"/> to percents.
	/// </summary>
	/// <param name="value"><see cref="double"/> value.</param>
	/// <returns>Percents.</returns>
	public static Unit Percents(this double value) => Percents((decimal)value);

	/// <summary>
	/// Convert the <see cref="decimal"/> to percents.
	/// </summary>
	/// <param name="value"><see cref="decimal"/> value.</param>
	/// <returns>Percents.</returns>
	public static Unit Percents(this decimal value) => new(value, UnitTypes.Percent);

	/// <summary>
	/// Convert string to <see cref="Unit"/>.
	/// </summary>
	/// <param name="str">String value of <see cref="Unit"/>.</param>
	/// <param name="throwIfNull">Throw <see cref="ArgumentNullException"/> if the specified string is empty.</param>
	/// <returns>Object <see cref="Unit"/>.</returns>
	public static Unit ToUnit(this string str, bool throwIfNull = true)
	{
		if (str.IsEmpty())
		{
			if (throwIfNull)
				throw new ArgumentNullException(nameof(str));

			return null;
		}

		var lastSymbol = str.Last();

		// Unit text has no digit grouping. Treat a comma in a localized value as a
		// decimal separator and reject mixed or repeated separators.
		var absolute = char.IsDigit(lastSymbol);
		var number = absolute ? str : str[..^1];
		var value = decimal.Parse(number.Replace(',', '.'), NumberStyles.Number & ~NumberStyles.AllowThousands, CultureInfo.InvariantCulture);

		if (absolute)
			return new(value, UnitTypes.Absolute);

		var type = char.ToLowerInvariant(lastSymbol) switch
		{
			'%' => UnitTypes.Percent,
#pragma warning disable CS0618
			'л' or 'l' => UnitTypes.Limit,
			'ш' or 's' => UnitTypes.Step,
			'п' or 'p' => UnitTypes.Point,
#pragma warning restore CS0618
			_ => throw new ArgumentException(LocalizedStrings.UnknownUnitMeasurement.Put(lastSymbol), nameof(str)),
		};

		return new(value, type);
	}

	/// <summary>
	/// Multiple <see cref="Unit.Value"/> on the specified times.
	/// </summary>
	/// <param name="unit">Unit.</param>
	/// <param name="times">Multiply value.</param>
	/// <returns>Result.</returns>
	public static Unit Times(this Unit unit, int times)
	{
		if (unit is null)
			throw new ArgumentNullException(nameof(unit));

		return new(unit.Value * times, unit.Type);
	}
}