# vendor/local-feed

This folder vendors the `Citiizen.Api` NuGet package the plugin compiles against,
so the GitHub Actions CI can restore it without a private NuGet feed.

`Citiizen.Api` is the public plugin SDK contract for the Citiizen game server:
the `Plugin` base class, the `[Plugin]` attribute, and the `Server`/`ILogger`
APIs plugins call into. The host process supplies the actual implementation at
runtime, so the version checked in here only needs to match the API surface
expected by `sqlAdminer.csproj`.

## Updating

When the contract bumps versions, drop the new `Citiizen.Api.X.Y.Z.nupkg` here
and update `<PackageReference Include="Citiizen.Api" Version="X.Y.Z" />` in
`sqlAdminer/sqlAdminer.csproj`.
