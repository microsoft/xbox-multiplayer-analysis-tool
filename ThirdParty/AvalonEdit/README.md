# AvalonEdit

XMAT builds [AvalonEdit](https://github.com/icsharpcode/AvalonEdit) from source for `net10.0-windows`.
The latest NuGet release, 6.3.1.120, only ships binaries for .NET Framework 4.6.2, .NET 6 and .NET 8.

- **Source:** upstream commit [`ed0bd14`](https://github.com/icsharpcode/AvalonEdit/commit/ed0bd149059469ac9bd39b13cf8a341b12a6c1da)
  (December 4, 2025; version 6.3.2, not yet released), which adds .NET 10 support.
- **License:** MIT, in [LICENSE](LICENSE). `XMAT/Resources/Sql/AvalonEdit.LICENSE.txt` ships the same notice with the application.
- **Component Governance:** [cgmanifest.json](cgmanifest.json) registers the upstream commit.

The files are byte-identical to upstream, except `ICSharpCode.AvalonEdit/ICSharpCode.AvalonEdit.csproj`:

- It builds for `net10.0-windows` only, with the `Microsoft.NET.Sdk` SDK.
- It doesn't sign the assembly. Upstream's key pair, `ICSharpCode.AvalonEdit.snk`, isn't included.
- It doesn't reference `Microsoft.SourceLink.GitHub` 8.0.0, whose `Microsoft.Build.Tasks.Git` dependency has a
  known vulnerability.

To update, copy the same paths from the new upstream commit, reapply the three project changes, and update the commit
in this file and in `cgmanifest.json`.
