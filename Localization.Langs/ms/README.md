# Malay language pack for StockSharp

Display StockSharp trading terms, menu labels and messages in Malay. Add this package to the application that uses StockSharp controls or the localization API.

```shell
dotnet add package StockSharp.Localization.ms
```

## Select Malay

StockSharp looks for language packs next to `StockSharp.Localization.dll` at startup. Set the language before creating the first view.

```csharp
using StockSharp.Localization;

LocalizedStrings.ActiveLanguage = "ms";
System.Console.WriteLine(LocalizedStrings.GetString("Buy"));
```

| Resource key | Malay |
| --- | --- |
| `Buy` | Beli |
| `Sell` | Jual |
| `Price` | Harga |

For a single label, use `LocalizedStrings.GetString("Price", "ms")` to leave the application language unchanged.

[All language packs](https://www.nuget.org/packages/StockSharp.Localization.all) · [Malay resources](https://github.com/StockSharp/StockSharp/blob/master/Localization.Langs/ms/strings.json)
