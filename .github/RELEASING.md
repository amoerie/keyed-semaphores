# Releasing KeyedSemaphores

The manually triggered [`release.yml`](workflows/release.yml) workflow publishes the
`KeyedSemaphores` NuGet package using [NuGet trusted publishing](https://learn.microsoft.com/en-gb/nuget/nuget-org/trusted-publishing),
so no long-lived NuGet API key is stored in GitHub. It only runs from `main`.
The regular `build.yml` workflow does not publish packages and does not need permission
to request OIDC tokens.

## One-time setup

1. Sign in to nuget.org with the account that owns the `KeyedSemaphores` package.
   Open **Trusted Publishing** from the account menu and add a GitHub policy:

   | Setting | Value |
   | --- | --- |
   | Repository owner | `amoerie` |
   | Repository | `keyed-semaphores` |
   | Workflow file | `release.yml` (file name only, not `.github/workflows/release.yml`) |
   | Environment | Leave empty; the workflow currently does not use a GitHub environment |
   | Policy owner | The account (or NuGet organization) that owns `KeyedSemaphores` |
   | Package glob pattern | `KeyedSemaphores` |

   Allow publishing new versions of existing packages. There is no need to allow
   publishing new packages or to grant unlisting permissions.

2. In the GitHub repository, open **Settings → Secrets and variables → Actions**
   and add a repository secret named `NUGET_USER`. Its value must be the
   authenticating account's **NuGet profile username**, not an email address,
   GitHub username (unless it is also the NuGet username), or NuGet organization name.

3. After the first successful trusted-publishing release, revoke the old long-lived
   API key on nuget.org if nothing else uses it.

## Making a release

1. In a PR against `main`:
   - Bump `<Version>` in `KeyedSemaphores/KeyedSemaphores.csproj` (for example `6.3.0`).
   - Add a matching entry at the top of `CHANGELOG.MD`, e.g. `# 6.3 January 5th, 2027`
     (use the full version, e.g. `# 6.3.1 ...`, for patch releases).
2. Merge the PR.
3. Open **Actions → release → Run workflow** and select the `main` branch.

The workflow then:

1. Reads the version from the csproj and fails if a tag with that name already exists.
2. Extracts the release notes for that version from `CHANGELOG.MD`, and fails if there is no entry.
3. Checks formatting, builds, tests (on all target frameworks, hence `windows-latest`) and packs.
4. Logs in to NuGet with `NuGet/login@v1`, which exchanges a GitHub OIDC token for an API key
   that is valid for one hour, and pushes the `.nupkg` and `.snupkg`.
5. Only after publishing succeeds, creates the tag (e.g. `6.3.0`, no `v` prefix, matching
   earlier releases) on the built commit, together with a GitHub Release that has the
   changelog notes and packages attached.

If the push to NuGet succeeds but creating the GitHub Release fails, simply re-run the
workflow: the tag does not exist yet, and `--skip-duplicate` makes the NuGet push a no-op.

## Optional environment protection

For stronger branch enforcement, create a GitHub environment such as `nuget`,
restrict its deployment branches to `main`, and optionally require approval.
Add `environment: nuget` to the `release` job and set the NuGet policy's
**Environment** field to `nuget` as well. The shell branch guard alone is not a
policy-level branch restriction, since workflows on other branches can be edited.

## Troubleshooting

- If login fails, check `NUGET_USER`, the policy owner, and that the policy identifies
  `amoerie/keyed-semaphores` and **`release.yml`**, not `build.yml` or the workflow
  display name `release`. If an environment is configured in the policy, the job must
  use the same environment.
- If NuGet shows the policy as pending full activation, publish within its seven-day
  activation window, or reactivate it before retrying.
- If login succeeds but pushing fails, verify that the policy owner owns `KeyedSemaphores`.
