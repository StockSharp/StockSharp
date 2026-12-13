# StockSharp FIX protocol types

Use shared FIX versions, message identifiers, logon settings and order conditions when implementing a FIX connector or gateway.

```shell
dotnet add package StockSharp.Fix.Core
```

## Choose the session version

Use the broker’s FIX specification to select the session version and message set. The shared constants keep the same spelling across session and message handlers.

```csharp
using StockSharp.Fix;

var sessionVersion = FixVersions.Fix42;
```

Use `FixLogonMessage` for the session handshake and `FixOrderCondition` for the FIX-specific order options. A venue with custom tags can implement its own dialect.

[API guide](https://doc.stocksharp.com/en/topics/api/connectors) · [Source](https://github.com/StockSharp/StockSharp/tree/master/Fix.Core) · [StockSharp.Fix.Dialects](https://www.nuget.org/packages/StockSharp.Fix.Dialects) · [StockSharp.Fix](https://www.nuget.org/packages/StockSharp.Fix)
