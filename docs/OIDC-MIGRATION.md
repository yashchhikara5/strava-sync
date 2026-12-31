# GitHub Actions OIDC migration (replace long-lived AWS keys)

Status: **blocked by AWS account plan — parked until upgrade.** Deploys still
authenticate with the long-lived `Strava-connect-v1` access key. The account
is on the new AWS free plan, where explicit identity-provider management is
an advanced feature that is not available, so step 1a cannot be completed
today (checked in the IAM console, 31 Dec 2026: no Identity providers
section). Decision: do not upgrade solely for OIDC; keep the static key and
harden around it (see "Interim hardening" below). The free plan expires
24 Jun 2027; revisit this runbook at upgrade — the prepared workflow change
and steps below remain valid then, but re-verify the immutable subject,
action pins and policy template against the repo at that time. Nothing here
changes the live deploy on its own.

Goal: the Deploy workflow assumes an IAM role via GitHub's OIDC provider
(short-lived credentials, minted per run) instead of using a static access
key stored in repository secrets.

Order matters. The AWS-side bootstrap (steps 1–3) must exist **before** the
workflow change lands, or deploys break. The old key stays untouched until
OIDC deploys are proven green.

## Why the subject string looks unusual

GitHub repositories created after 15 July 2026 use an *immutable* OIDC
subject claim that embeds the owner and repository IDs:

```
repo:yashchhikara5@55747425/strava-sync@1508586112:ref:refs/heads/main
```

The classic `repo:yashchhikara5/strava-sync:ref:refs/heads/main` form will
**not** match and every assume-role call will fail with
`Not authorized to perform sts:AssumeRoleWithWebIdentity`. Use the exact
immutable string with `StringEquals` — no wildcards.

Consequences of the branch-pinned subject:

- `push` to `main` and `workflow_dispatch` **run from `main`** produce the
  identical subject, so one trust condition covers both triggers.
- Dispatching the workflow from any other branch will fail at the
  credentials step. That is intended: only `main` code can deploy. Always
  choose branch = `main` under "Run workflow".
- If a GitHub Environment is ever added to the deploy job, the subject
  switches to `...:environment:<name>` and the ref form stops matching.
  The trust policy must be updated **before** such a workflow change, and
  the environment needs a deployment-branch policy restricted to `main`.

## Step 1 — AWS console bootstrap (one time, admin identity)

Do this signed in as an admin IAM identity **with MFA** — never root, and
never the `Strava-connect-v1` deploy user (its policy deliberately cannot
create OIDC providers or roles). Before creating anything, confirm the
console shows the intended account ID/alias.

### 1a. OIDC identity provider (once per AWS account)

1. AWS Console → IAM → **Identity providers**.
2. If `token.actions.githubusercontent.com` is already listed (another
   project may have created it — there can be only one per account), open
   it, confirm audience `sts.amazonaws.com` is present (add it if missing),
   and check which other roles trust it before reusing. Then skip to 1b.
3. Otherwise **Add provider** → **OpenID Connect**:
   - Provider URL: `https://token.actions.githubusercontent.com`
   - Audience: `sts.amazonaws.com`
   - **Add provider**.
4. No thumbprint to type: since July 2024 AWS validates GitHub's endpoint
   against its trusted root CA library; the thumbprint is optional/ignored
   for GitHub. Do not copy one from an old tutorial.

### 1b. IAM role `strava-sync-github-deploy`

1. IAM → **Roles** → **Create role** → **Custom trust policy**.
   (Do not use the "Web identity" wizard path: it generates a wildcard
   `repo:ORG/REPO:*` `StringLike` condition that would need editing anyway.)
2. Paste this trust policy exactly, replacing `<ACCOUNT_ID>` with the AWS
   account ID:

   ```json
   {
     "Version": "2012-10-17",
     "Statement": [
       {
         "Effect": "Allow",
         "Principal": {
           "Federated": "arn:aws:iam::<ACCOUNT_ID>:oidc-provider/token.actions.githubusercontent.com"
         },
         "Action": "sts:AssumeRoleWithWebIdentity",
         "Condition": {
           "StringEquals": {
             "token.actions.githubusercontent.com:aud": "sts.amazonaws.com",
             "token.actions.githubusercontent.com:sub": "repo:yashchhikara5@55747425/strava-sync@1508586112:ref:refs/heads/main"
           }
         }
       }
     ]
   }
   ```

3. Next → skip adding permission policies → role name
   `strava-sync-github-deploy` → **Create role**.
4. Open the role → **Permissions** → **Add permissions** → **Create inline
   policy** → **JSON** → paste the full contents of
   `infra/AWS_DEPLOY_POLICY_TEMPLATE.json`, replacing **all 28** `<ACCOUNT_ID>` and **all 22** `<REGION>` placeholders
   (region = `ap-south-1`) → Next → policy name
   `strava-sync-deploy` → **Create policy**.
   This is the same proven permission set the deploy user has today; do not
   add or trim anything during the auth migration.
5. Role summary → **Maximum session duration: 1 hour** (edit if it shows
   anything else). Deploys take minutes; the workflow requests 3600s
   explicitly, and raising the ceiling should require a console visit.

### 1c. Post-creation diff checks (do not skip)

Re-open the role and verify, character for character:

- [ ] Trust policy: `StringEquals` (not `StringLike`), exact immutable
      subject above, audience `sts.amazonaws.com`, no wildcards, correct
      account ID in the federated principal ARN.
- [ ] Inline policy `strava-sync-deploy`: all 17 statements from
      `infra/AWS_DEPLOY_POLICY_TEMPLATE.json` present, all 28
      `<ACCOUNT_ID>` and 22 `<REGION>` placeholders replaced, nothing extra.
- [ ] **No managed policies attached** to the role (wizard defaults are
      the classic accident) and no permissions boundary surprises.
- [ ] Maximum session duration = 1 hour.
- [ ] Note the role ARN and creation date (the ARN goes in step 2; record
      the date in the README deploy section when the workflow lands).

## Step 2 — GitHub repository variables

Repo → Settings → Secrets and variables → Actions → **Variables** tab →
New repository variable:

| Variable | Value |
| --- | --- |
| `AWS_DEPLOY_ROLE_ARN` | `arn:aws:iam::<ACCOUNT_ID>:role/strava-sync-github-deploy` (copy from the role page) |
| `AWS_REGION` | `ap-south-1` |

These are variables, not secrets: a role ARN is an identifier, not a
credential, and keeping it readable makes debugging possible. Leave all
existing secrets — including `AWS_ACCESS_KEY_ID`,
`AWS_SECRET_ACCESS_KEY` and the `AWS_REGION` secret — exactly as they are
for now.

## Step 3 — Branch protection check (before the key is deleted)

Push-to-`main` is push-to-deploy with the full deploy policy, so `main`
protection is the real gate once the key is gone. In repo Settings →
Branches / Rules → Rulesets, confirm or set a floor on `main`:

- [ ] Force-push blocked, branch deletion blocked.
- [ ] Only the owner can push (no extra collaborators with write access
      unless deliberate).
- [ ] GitHub account itself protected with passkey/2FA.

Required-PR/review is not demanded here — it would break the solo
push-to-deploy flow. Force-push/delete protection is free.

## Step 4 — Workflow change (only after steps 1–2)

One commit to `.github/workflows/deploy.yml` (plus README deploy table):

- Split into two jobs: `build` (checkout, test, publish, upload the two
  Lambda zips as an artifact; no `id-token`, no AWS/Strava secrets) →
  `deploy` (`needs: build`, job-level
  `permissions: {contents: read, id-token: write}`, downloads the zips,
  assumes the role, runs Terraform/webhook/reconcile as today).
  `id-token: write` must be on the deploy job only, never top-level —
  otherwise every future job in the file silently gains token-minting.
- `aws-actions/configure-aws-credentials` with
  `role-to-assume: ${{ vars.AWS_DEPLOY_ROLE_ARN }}`,
  `aws-region: ${{ vars.AWS_REGION }}`,
  `role-duration-seconds: 3600`, `mask-aws-account-id: true`, and a
  session name carrying the run ID/attempt for CloudTrail traceability.
- All actions pinned by full commit SHA with a `# vX.Y.Z` comment;
  Dependabot (`github-actions` ecosystem) added so pins get update PRs.
- Immediately after assuming the role, a fail-closed identity check:
  assert the caller ARN matches
  `*:assumed-role/strava-sync-github-deploy/*`, exit 1 otherwise.
- Remove the `AWS_ACCESS_KEY_ID` / `AWS_SECRET_ACCESS_KEY` env vars and
  the old `aws logout` "Refresh AWS credentials" step (a static-key-era
  workaround that could clear the freshly assumed session).
- Warning comment in the workflow (see below).

**Never** add `pull_request_target` or `workflow_run` triggers to this
workflow, and never check out PR code in a job that has `id-token: write`:
that combination lets untrusted code mint a token and assume the deploy
role. The current triggers (`push` to `main`, `workflow_dispatch`) are the
safe set.

## Step 5 — Prove it, then retire the key

Each step gated on the previous one being green:

1. Push the workflow commit to `main`. The push itself is the first OIDC
   deploy. Verify: credentials step succeeds, identity check shows the
   assumed-role ARN (not the IAM user), Terraform apply green,
   `strava.json` still fresh on the site.
2. **Run workflow** from `main` with `reconcile = true`. Proves the
   `workflow_dispatch` subject and the `lambda invoke` permission under
   the role. Verify green + heartbeat.
3. IAM → Users → `Strava-connect-v1` → Security credentials →
   **deactivate** (not delete) the access key. Run one more dispatch
   deploy from `main`; verify green. This proves nothing still depends
   on the key.
4. Check the key's last-used timestamp (and CloudTrail if needed) for any
   non-CI consumer. Only then: delete the access key, and delete the
   GitHub secrets `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY` and
   `AWS_REGION` (now a variable). Delete the `Strava-connect-v1` user
   itself only after confirming nothing else uses it — a keyless user is
   inert, so when in doubt, leave it.
5. Update the README deploy section to describe OIDC as done, with the
   role ARN and creation date.

## Rollback

- Before key deactivation: revert the workflow commit. The secrets are
  still in place, so the static-key deploy works as before; the
  provider/role can stay, they are inert without a workflow assuming them.
- After deactivation: **reactivate the key first, then** push the revert
  commit — otherwise the revert push itself triggers a failing deploy.
- After deletion: rollback means creating a new key, re-adding the two
  secrets, then reverting. Still possible, just slower — which is why
  deletion is last and gated on two green OIDC deploys plus one green
  deploy with the key deactivated.

## Failure triage

- `Not authorized to perform sts:AssumeRoleWithWebIdentity` at the
  credentials step = trust mismatch. Check: immutable subject exact,
  dispatch branch is `main`, no environment on the job, provider audience
  includes `sts.amazonaws.com`.
- `AccessDenied` later in Terraform = permissions-policy copy error.
  Check placeholder substitution and that all 17 statements are present.
- Expired-token errors mid-job = session duration. OIDC credentials do
  not refresh mid-job; a job that outlives its session fails partway,
  possibly holding the Terraform state lock until timeout. If that ever
  happens, check no apply is actually running, then
  `terraform -chdir=infra force-unlock <LOCK_ID>` with the lock ID from
  the error output. Raising the session length means changing both the
  role's maximum (console) and `role-duration-seconds` (YAML) — deliberate
  friction.

## Interim hardening while OIDC is blocked (deploy-policy tightening)

The template was tightened on 31 Dec 2026. **Template only — not applied
until the steps below are done by hand.** What changed versus the previous
template:

- IAM role/policy actions scoped to the two `strava-sync-*-role` ARNs.
  `iam:CreatePolicyVersion` / `iam:SetDefaultPolicyVersion` and the
  `policy/strava-sync-*` resource removed (no customer-managed policy is
  deployed); `iam:AttachRolePolicy`/`DetachRolePolicy` conditioned to the
  AWS-managed `AWSLambdaBasicExecutionRole` only. `iam:PassRole` remains
  scoped to the two roles and `lambda.amazonaws.com` only (EventBridge does
  not pass a role here — it invokes via a Lambda resource permission).
  `iam:PutRolePolicy` on the two roles is inherent to Terraform managing
  their inline policies; it is no longer usable on any other role.
- Lambda, SQS, DynamoDB, log-group, alarm, SNS and EventBridge actions
  scoped to the `strava-sync-*` resource ARNs in `<REGION>` (no more
  `Resource: "*"` except `lambda:CreateEventSourceMapping`, which does not
  support resource-level permissions and is instead conditioned with
  `lambda:FunctionArn` = the worker function).
- Removed as unused by Terraform/workflow: the whole SSM statement
  (parameters are created outside Terraform and read by the worker role,
  not the deploy identity), the site-bucket statement (the worker writes
  `strava.json`, not the deploy identity), runtime log actions
  (`CreateLogStream`/`PutLogEvents`/`GetLogEvents`), Lambda alias/version
  actions, `lambda:InvokeFunctionUrl` (a permission action string, not a
  deploy API call), `sqs:ListQueues`, `dynamodb:ListTables`/`DescribeBackup`.
- Terraform state objects scoped to `strava-sync/terraform.tfstate` and its
  `.tflock` lock object.
- Added where Terraform needs them and they were missing, all scoped:
  `iam:UpdateAssumeRolePolicy`, `iam:DetachRolePolicy`,
  `lambda:UpdateEventSourceMapping`, `dynamodb:DeleteTable`, tag/untag
  actions, and S3 bucket-configuration reads for the state bucket.

Residual risk, stated plainly: a leaked deploy key can still rewrite the two
Lambda execution roles' inline policies and update the two functions' code.
That is inherent to a Terraform deploy identity for this stack; tightening
bounds the blast radius to `strava-sync-*` resources instead of the account.

### Apply steps (Yash, manual — template does not self-apply)

1. IAM → Users → `Strava-connect-v1` → Permissions → open the existing
   inline/managed deploy policy. **Save a copy of the current JSON first**
   (that copy is the rollback).
2. Replace it with `infra/AWS_DEPLOY_POLICY_TEMPLATE.json`, replacing all
   28 `<ACCOUNT_ID>` and 22 `<REGION>` placeholders (`ap-south-1`). If the
   policy is customer-managed, save as a new version and set it default —
   the previous version then remains available for rollback.
3. Run **Deploy** (Actions → Deploy → Run workflow, branch `main`,
   reconcile = false) and verify green. Then optionally one reconcile =
   true run to prove `lambda:InvokeFunction` under the tightened policy.
4. If the deploy fails with `AccessDenied`, note the exact action/resource
   from the error, restore the saved previous policy (or set the previous
   version default), re-run Deploy to confirm green, and record the missing
   action in this section before retrying — do not widen back to `"*"`.


## Known follow-ups (separate slices, not this migration)

- Least-privilege tightening of `infra/AWS_DEPLOY_POLICY_TEMPLATE.json`:
  done in the template (31 Dec 2026, see "Interim hardening"); the live
  user policy still needs the manual re-copy described there. When the
  template changes, the live policy must be re-copied manually — the
  template in this repo is the source of truth.
- The OIDC provider and deploy role deliberately live **outside** the
  Terraform state they deploy: a deploy identity that can rewrite its own
  trust policy is a privilege-escalation path, and a bad apply must not be
  able to delete the identity running it.
- Renaming the repo or owner changes the name segments of the subject
  (IDs stay): update the trust `sub` if that ever happens.
- Future projects share the one OIDC provider and get their own roles;
  deleting the provider would break all of them.
