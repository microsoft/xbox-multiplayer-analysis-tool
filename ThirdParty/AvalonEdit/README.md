# AvalonEdit source build

XMAT builds this MIT-licensed dependency from source as part of its normal solution
build. It does not consume the public `AvalonEdit` NuGet binary or require a private
package feed. The SQL editor's behavior is unchanged.

## Provenance and local changes

`ICSharpCode.AvalonEdit` is copied from
[`icsharpcode/AvalonEdit` at `ed0bd149059469ac9bd39b13cf8a341b12a6c1da`](https://github.com/icsharpcode/AvalonEdit/tree/ed0bd149059469ac9bd39b13cf8a341b12a6c1da/ICSharpCode.AvalonEdit).
That source snapshot identifies itself as 6.3.2; this is an XMAT source build, not a
claim to consume an official 6.3.2 NuGet release. Only its project file is modified:

- Use `Microsoft.NET.Sdk`, target only `net10.0-windows` (not .NET 8 or .NET Framework),
  and match XMAT's x64 solution and publish configuration.
- Remove the explicit Source Link 8.0.0 package; .NET 10 includes Source Link tooling.
- Disable package creation, align the project dependency identity with its assembly
  name, and add assembly metadata recording the source build and pinned upstream commit.

The library has no NuGet package dependencies. WPF and Windows Forms come from the
.NET 10 Windows Desktop framework. The upstream strong-name key is retained for
assembly identity only; it is publicly distributed upstream, not a private XMAT
signing credential or a code-signing/provenance guarantee.

`upstream.json` records the source revision, target and local changes. XMAT copies
it and `LICENSE` into `Resources/Sql/AvalonEdit.source.json` and
`Resources/Sql/AvalonEdit.LICENSE.txt` in build and publish outputs. Individual source
copyright notices are retained. The source-build metadata is also embedded in the
compiled assembly; the SDK records the XMAT revision in its informational version.

## Building and validation

Use the repository's .NET 10 SDK selection and normal commands from the repository
root; no bootstrap script, submodule initialization or separate dependency download
is needed:

```powershell
dotnet build XboxMultiplayerAnalysisTool.sln -c Release
dotnet test XMAT.Tests\XMAT.Tests.csproj -c Release -p:Platform=x64 --no-build --filter "FullyQualifiedName~SqlQuery"
```

CI builds the dependency in both configurations and verifies that distributed GUI
and CLI outputs contain its assembly, notice and provenance. The SQL workspace
tests check the loaded dependency's .NET 10 target and provenance as well as editor,
completion, undo and workspace integration behavior.

Source-building is the implementation of the in-house-build route, not a claim of
SFI certification. Maintainers must confirm the approved build/release environment
and any required component registration or provenance approval before release.

## Updating

Select and review an immutable upstream commit, replace the library directory and
license from that commit, and reapply only the project-file changes listed above.
Update both `upstream.json` and the `AvalonEditUpstreamCommit` assembly metadata.
Compare the snapshot against upstream to ensure that no other source changes or
precompiled assemblies were introduced. Review dependency and framework support,
run the SQL workspace regressions in Debug and Release, and verify build and publish
outputs before approving the update. Never update from an unpinned moving branch.
