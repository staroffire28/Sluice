# Contributing to Sluice

Thanks for your interest! Bug reports, ideas and pull requests are welcome. Please follow our [Code of Conduct](CODE_OF_CONDUCT.md).

## Getting started

Requirements: .NET 10 SDK.

```bash
git clone https://github.com/staroffire28/Sluice.git
cd Sluice
dotnet build Sluice.Portal.sln -c Release
```

See the [user guide](docs/guia-usuario/README.md) for how to run the portal.

## Pull requests

- Open an issue first for large changes so we can agree on the approach.
- Keep each PR focused on one change.
- Make sure `dotnet build` succeeds and the tests pass before pushing. CI runs them against a real SQL Server; locally on Windows, `pwsh Sluice.Portal.Tests/run-all-tests.ps1` does the same with Docker (see the script header for details).
- The UI tests (Sluice.Portal.UITests) need Chromium once: build in Release, then run `pwsh Sluice.Portal.UITests/bin/Release/net10.0/playwright.ps1 install chromium`; their layout checks are calibrated for Windows (Segoe UI).
- Never commit secrets: `.env` and `appsettings.Development.json` are ignored on purpose.

## License

By contributing you agree that your contributions are licensed under the
[Apache License 2.0](LICENSE).

## Support the project

If Sluice is useful to you, you can support its development on
[Ko-fi](https://ko-fi.com/staroffire28).
