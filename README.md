# Strava Portfolio Sync

Keeps the Strava section on [yashchhikara.com](https://yashchhikara.com) current from Strava. When I log an activity (a Garmin run or ride, or a Hevy gym session that syncs to Strava), a webhook fires, the service updates its store, and it rewrites `/strava.json` in the site bucket. The file carries the card sentences, the totals, best efforts and one bucket per week for the 12-week chart. The website reads that file on load.

Built with .NET 10, AWS Lambda (Function URL + SQS), DynamoDB, SSM Parameter Store, S3 and Terraform.

## How it works

```
Strava webhook
     │  POST /webhooks/strava   (create / update / delete)
     ▼
Webhook Lambda (Function URL)
     │  verify token, check athlete id, push message
     ▼
SQS queue ──(3 failed receives)──▶ DLQ ──▶ CloudWatch alarm ──▶ SNS email
     │
     ▼
Worker Lambda (SQS trigger, batch item failures)
     │  apply the whole batch, then publish strava.json once
     │  delete / 404 event: tombstone the item
     │  create/update event: GET /activities/{id}, upsert item
     ▼
DynamoDB (one item per activity)     SSM SecureString (client id, secret, refresh token)
     │                                    │ refresh token rotated on every refresh and saved back
     ▼
S3  s3://<site-bucket>/strava.json  ──▶  fitness + runner card text on yashchhikara.com

EventBridge (every 6 days) ──▶ Worker Lambda reconcile: reload everything from
Strava, delete anything Strava no longer returns, republish.
```

## Layout

| Path | What it is |
| --- | --- |
| `src/StravaSync.Core` | Models, activity classifier, card formatter, webhook rules, event processor |
| `src/StravaSync.Webhook` | Public webhook Lambda: handshake (GET), events (POST) → SQS |
| `src/StravaSync.Worker` | SQS Lambda: Strava API client (token refresh), DynamoDB store, S3 publisher |
| `tests/StravaSync.Tests` | NUnit tests: core logic, event flow, API client, store mapping, webhook paths |
| `infra/` | Terraform: Function URL, Lambdas, SQS + DLQ, DynamoDB, IAM, alarms, reconcile schedule |
| `scripts/strava_oauth.py` | One-time helper: Strava login → refresh token |
| `.github/workflows/deploy.yml` | Test, publish, `terraform apply`, register webhook, optional backfill |

## Card rules

- Runs: `Run`, `TrailRun`, `VirtualRun` … (any sport type ending in `run`).
- Strength: `WeightTraining` (where Hevy workouts land) and `Crossfit`.
- Rides: `Ride`, `VirtualRide`, `GravelRide`, `MountainBikeRide`, `EBikeRide` … (e-bike rides count as rides; the card says "rides", not "unassisted rides").
- Everything else (`Workout`, `Swim`, `Yoga`, …) is "other": stored, and counted in `stats.other_sessions` so nothing logged is invisible. `Workout` is Strava's catch-all, so it is not guessed into strength.
- Fitness card: strength sessions this year + rides all time.
- Runner card: runs all time, run km this year, plus the best-effort line.
- Best efforts (5K 24:15, 10K 49:19, half 1:46:21) are not in Strava's activity list (they only appear on a detailed single-activity fetch), so they live in one place: `CardFormatter.BestEffortList`. The card sentence and `stats.best_efforts` both derive from it.
- "This year" and the current chart week are computed in athlete local time (Asia/Kolkata), matching how activities bucket by local start time — not UTC.
- The payload also carries `other_sessions`, elevation gain (all time and this year), `current_streak_days` and `latest_activity` (no activity name, on purpose). The `cards` sentences stay in the file as a human-readable summary even though the site renders `stats`.

## Hardening notes

Things that break in a webhook → queue → store → publish pipeline, and how this one handles them:

- **Out-of-order and duplicate events.** SQS is at-least-once and unordered. Every store write is stamped with the webhook `event_time`; an event older than the last write for that activity is ignored, and deletes leave a tombstone so a redelivered create cannot resurrect a deleted activity. A redelivery of the same event re-applies idempotently.
- **Deleted or private activities.** A create/update whose GET answers 404 (deleted, or made private) removes the activity from the store, so it leaves the public site. The scheduled reconcile also diffs ids and deletes anything Strava no longer returns — the store can genuinely be rebuilt from Strava.
- **Publish once per batch.** A batch of 10 applies all 10 records, then does one store read and one S3 write. The write is skipped entirely when the published file already carries the same content (ignoring `updated_at`); reconcile always writes, so `updated_at` doubles as a heartbeat.
- **Refresh-token rotation.** Strava rotates the refresh token on every refresh, so concurrent containers refreshing with the same token could invalidate each other. The access token is persisted in SSM (`/strava-sync/access-token` + expiry) and reused while it has >5 minutes of validity, so cold starts normally skip refreshing entirely; when a refresh is needed it runs under a DynamoDB conditional-write lock (owner + 30s expiry, bounded wait, steal after expiry) and re-reads the stored tokens under the lock before refreshing. Reserved concurrency would also serialise this, but the account's Lambda concurrency limit is too low to reserve any — an earlier deploy failed on exactly that, which is why the lock exists.
- **Rate limits and permanent errors.** 429/5xx retry a few times honouring `Retry-After`, then fall back to SQS redelivery. Other 4xx answers are acknowledged after logging instead of burning receives into the DLQ. The HTTP timeout (15s) sits well inside the Lambda timeout (60s).
- **Pagination cap.** Reconcile fails loudly if Strava returns a full page at the cap instead of silently truncating (which would make reconcile delete the "missing" activities).
- **Alarms.** A message landing in the DLQ alarms immediately. The worker logs a heartbeat after every successful publish/reconcile; seven silent days alarm as "publish stale" (CloudWatch caps alarm evaluation at one week, so the reconcile runs every 6 days to guarantee a heartbeat inside that window; silence means broken, not quiet). Both go to an SNS topic; set the `ALERT_EMAIL` secret to receive them (one confirmation click required).
- **Privacy.** Activity names are never stored — they can contain locations and people, and nothing displays them.
- **Deploys.** One at a time (workflow concurrency group) and Terraform state locking is never disabled. Known follow-up, blocked: move from long-lived AWS access keys to GitHub Actions OIDC. The runbook is [docs/OIDC-MIGRATION.md](docs/OIDC-MIGRATION.md) — identity-provider management is an advanced feature unavailable on the account's current AWS free plan, so OIDC is parked until upgrade (free plan expires 24 Jun 2027) and deploys keep using the access key, hardened by the tightened deploy-policy template in `infra/AWS_DEPLOY_POLICY_TEMPLATE.json` (apply steps in the runbook; template changes do not self-apply).

## Local development

```bash
dotnet test                       # 65 NUnit tests
dotnet build
```

### One-time Strava login

Create an API app at https://www.strava.com/settings/api with callback domain `localhost`, put `STRAVA_CLIENT_ID` and `STRAVA_CLIENT_SECRET` in an env file, then:

```bash
python3 scripts/strava_oauth.py --env-file /path/to/.env.local
```

Open the printed URL, click **Authorize**, and the script saves `STRAVA_REFRESH_TOKEN` and `STRAVA_ATHLETE_ID` back to the env file. Nothing secret is printed.

Then create the three SSM parameters the worker reads (Terraform deliberately does not manage them, so the values stay out of state and CI):

```bash
aws ssm put-parameter --name /strava-sync/client-id --type SecureString --value "<client id>"
aws ssm put-parameter --name /strava-sync/client-secret --type SecureString --value "<client secret>"
aws ssm put-parameter --name /strava-sync/refresh-token --type SecureString --value "<refresh token>"
```

## Deploy

Add these repository secrets under Settings → Secrets and variables → Actions:

| Secret | Value |
| --- | --- |
| `AWS_ACCESS_KEY_ID` | Deploy IAM user key (see `infra/AWS_DEPLOY_POLICY_TEMPLATE.json`) |
| `AWS_SECRET_ACCESS_KEY` | Secret key of that user |
| `AWS_REGION` | For example `ap-south-1` |
| `SITE_BUCKET` | Portfolio bucket name (the one that serves yashchhikara.com) |
| `TF_STATE_BUCKET` | Private bucket for Terraform state, for example `yash-strava-sync-tfstate` |
| `STRAVA_CLIENT_ID` | From the Strava API app (webhook registration step) |
| `STRAVA_CLIENT_SECRET` | From the Strava API app (webhook registration step) |
| `STRAVA_ATHLETE_ID` | `63952679` |
| `STRAVA_VERIFY_TOKEN` | Any random string, shared with the webhook handshake |
| `ALERT_EMAIL` | Optional. Email for DLQ/staleness alarms; confirm the SNS subscription once |

Then run **Deploy** (Actions → Deploy → Run workflow) with **reconcile = true** the first time. That creates the AWS resources, registers the Strava webhook subscription against the Function URL, and backfills every existing Strava activity into DynamoDB before writing the first `strava.json`.

After that:

- New, edited or deleted activities arrive through the webhook within seconds.
- An EventBridge schedule reconciles every 6 days everything from Strava, so missed webhooks heal themselves.
- To reload everything on demand, run **Deploy** again with **reconcile = true**, or:

```bash
aws lambda invoke --function-name strava-sync-worker --payload '{}' --cli-binary-format raw-in-base64-out out.json
```

- To reset the Strava connection, run `scripts/strava_oauth.py` again and update the `/strava-sync/refresh-token` SSM parameter. Terraform never overwrites a rotated refresh token.
