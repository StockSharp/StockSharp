# Burmese language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Burmese. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.my
```

## Select Burmese

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "my";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Burmese |
| --- | --- |
| `Buy` | ဝယ်ယူရန် |
| `Sell` | ရောင်းရန် |
| `Price` | စျေးနှုန်း |

For a single label, use `LocalizedStrings.GetString("Price", "my")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Burmese resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/my/strings.json)
