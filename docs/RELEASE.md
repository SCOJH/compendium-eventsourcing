# Releasing a new version

This repository ships one NuGet package, `Compendium.Adapters.PostgreSQL`. A pushed tag releases it, through `.github/workflows/release.yml`.

## Once: the right to publish

The workflow holds no key. It asks nuget.org for one that lasts an hour, and nuget.org gives it only when a trusted publishing policy
matches the run. The policy is made by hand, on nuget.org, under the name of the user, **Trusted Publishing**:

| Field | Value |
|---|---|
| Package owner | `sachahennaut`, the owner of the package and the `user` of the login step |
| Repository Owner | `SCOJH` |
| Repository | `compendium-eventsourcing` |
| Workflow File | `release.yml`, without its folder |
| Environment | empty: the job declares none |

The name of the repository must be the current one. It was `eventsourcing` once, and a policy with that name matches nothing any more.
A policy that nuget.org shows as temporarily active stays so for seven days, and becomes permanent with the first publication.

An API key in the secret `NUGET_API_KEY` is the fallback when the login fails. The repository has none today.

## Cutting a release

1. Bump nothing in the code: [MinVer](https://github.com/adamralph/minver) reads the version from the tag.
2. The `Compendium.*` packages this one depends on must be on nuget.org already, else nobody can install it.
3. Tag a commit of `main` whose CI is green, with the prefix `v`:
   ```bash
   git tag v1.1.0-preview.4 <commit>
   git push origin v1.1.0-preview.4
   ```
4. The workflow restores, builds, runs every test on both targets and packs. It then checks that the package has the version of the
   tag, that nuget.org does not have it, and that it holds a credential. Nothing has left the runner at this point.
5. It pushes to nuget.org, creates the GitHub Release with the package attached, and copies the package to GitHub Packages.
6. Check that it arrived. nuget.org needs a few minutes to index it:
   ```bash
   curl -s https://api.nuget.org/v3-flatcontainer/compendium.adapters.postgresql/index.json
   ```
   A green run is not enough: those of `v1.1.0-preview.1` and `v1.1.0-preview.3` were green, and nuget.org has neither.

## Versioning policy

- [Semver](https://semver.org). A tag with `-preview`, `-rc`, `-alpha` or `-beta` makes a pre-release on GitHub.
- A version is a preview as long as a `Compendium.*` package it depends on is one.
- A number is used once, and a tag is never moved. nuget.org does not delete a package, it only hides it.

## When a release fails

| Where it stops | What is out | What to do |
|---|---|---|
| before "Push to nuget.org" | nothing | Fix the cause. For a missing policy, "Re-run failed jobs" is enough, on the same tag. For a change in the code, tag the next number |
| "Push to nuget.org" | nothing, or the package without its symbols | Look at the address of step 6. If the version is there, go on by hand or publish the next number: a second run refuses this one |
| "Create GitHub Release" | nuget.org | Create it by hand: `gh release create <tag> --generate-notes --prerelease` |
| "Push to GitHub Packages" | nuget.org and the GitHub Release | Push the package attached to the GitHub Release, or leave it: nuget.org is the reference |

A wrong package that reached nuget.org is unlisted there, and the next number replaces it.

- **`Token exchange failed (HTTP 401) ... No matching trust policy`**: a field of the policy differs from the table above.
- **`nuget.org answers 200`**: the version exists. Tag the next one.
- **`does not have the version of the tag`**: the commit has another tag that MinVer read, or the prefix of the tag is not `v`.
- **NU1102 on a `Compendium.*` package**: `Directory.Packages.props` asks for a version nuget.org does not have.
