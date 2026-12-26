# Working on LiteMail

Use Node.js 24, .NET 10 and Windows with Edge for the full local checks. Run these commands from the repository root.

```powershell
npm.cmd ci
npm.cmd run lint
npm.cmd run build
npm.cmd test
dotnet build desktop -c Release
dotnet build server -c Release
dotnet run --project tests/Storage -c Release
```

Keep changes focused and include a regression test for behavior changes. Use Prettier on changed JavaScript code. See [native tests](docs/guide.md#tests) and [isolated protocol tests](docs/guide.md#additional-tests).

Use fictional accounts and a fresh demo profile for screenshots. Keep private configuration outside the checkout. Review the staged diff before committing. See [security reporting](SECURITY.md) for sensitive issues.

By submitting a contribution, you agree to license it under the [MIT License](LICENSE).
