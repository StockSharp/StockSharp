# Contributing to StockSharp

## STSH rewards

[![100 STSH for a bug fix, 500 STSH for an improvement, 1,000 STSH for a new connector](.github/stsh-rewards.svg)](https://stocksharp.com/en/stsh/)

We review merged pull requests for [StockSharp Coin (STSH)](https://stocksharp.com/en/stsh/) rewards. For a new connector, submit your pull request to [StockSharp/Connectors](https://github.com/StockSharp/Connectors/blob/main/CONTRIBUTING.md).

### How to claim a reward

1. **Save your wallet address.** Add an address you control on the Base network to your [StockSharp profile](https://stocksharp.com/en/profile/).
2. **Send us the merged pull request.** Email [info@stocksharp.com](mailto:info@stocksharp.com) from your registered address. Include the pull request URL and a brief description of what changed.
3. **Receive STSH on Base.** Once we approve the reward, we send it to the address in your profile.

> [!IMPORTANT]
> Keep your wallet address out of the pull request. We will never ask for your private key or recovery phrase.

## Submitting a pull request

Open a pull request against `master`. Explain what changed and which tests you ran.

For a bug fix, include the input, the expected result and what actually happened. Add a regression test when possible. A short sequence of market data and order messages often makes a good test for a trading engine fix.

Keep account details and keys out of examples and logs.
