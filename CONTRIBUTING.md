# Contributing

Read [AGENTS.md](AGENTS.md) for the engineering, safety, and review requirements. Branch from `main`, use the pinned SDK, and run the locked restore, Release build, and tests in [README.md](README.md).

Keep package versions in `Directory.Packages.props`. For an intentional dependency update, run `dotnet restore --force-evaluate`, review the lockfile changes and audit output, and verify with `dotnet restore --locked-mode`.

Add user-visible changes to the Unreleased section of [CHANGELOG.md](CHANGELOG.md). Open a PR against `main` with a summary and verification results, and request independent review.
