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
SQS queue ──(3 failed receives)──▶ DLQ
     │
     ▼
Worker Lambda (SQS trigger, batch item failures)
     │  delete event: remove item and republish
     │  create/update event: GET /activities/{id}, upsert item, republish
     ▼
DynamoDB (one item per activity)     SSM SecureString (client id, secret, refresh token)
     │                                    │ refresh token rotated on every refresh and saved back
     ▼
S3  s3://<site-bucket>/strava.json  ──▶  fitness + runner card text on yashchhikara.com
```

## Layout

| Path | What it is |
| --- | --- |
| `src/StravaSync.Core` | Models, activity classifier, card formatter, webhook rules, event processor |
| `src/StravaSync.Webhook` | Public webhook Lambda: handshake (GET), events (POST) → SQS |
| `src/StravaSync.Worker` | SQS Lambda: Strava API client (token refresh), DynamoDB store, S3 publisher |
| `tests/StravaSync.Tests` | NUnit tests for the core logic and the event flow |
| `infra/` | Terraform: Function URL, Lambdas, SQS + DLQ, DynamoDB, SSM, IAM, CloudWatch |
| `scripts/strava_oauth.py` | One-time helper: Strava login → refresh token |
| `.github/workflows/deploy.yml` | Test, publish, `terraform apply`, register webhook, optional backfill |

## Card rules

- Runs: `Run`, `TrailRun`, `VirtualRun` … (any sport type ending in `run`).
- Strength: `WeightTraining` (where Hevy workouts land).
- Rides: `Ride`, `VirtualRide`, `GravelRide`, `MountainBikeRide` …
- Fitness card: strength sessions this year + rides all time.
- Runner card: runs all time, run km this year, plus the best-effort line.
- Best efforts (5K 24:15, 10K 49:19, half 1:46:21) are not in Strava's activity list; edit `CardFormatter.BestEfforts`.

## Local development

```bash
dotnet test                       # 20 NUnit tests
dotnet build
```

### One-time Strava login

Create an API app at https://www.strava.com/settings/api with callback domain `localhost`, put `STRAVA_CLIENT_ID` and `STRAVA_CLIENT_SECRET` in an env file, then:

```bash
python3 scripts/strava_oauth.py --env-file /path/to/.env.local
```

Open the printed URL, click **Authorize**, and the script saves `STRAVA_REFRESH_TOKEN` and `STRAVA_ATHLETE_ID` back to the env file. Nothing secret is printed.

## Deploy

Add these repository secrets under Settings → Secrets and variables → Actions:

| Secret | Value |
| --- | --- |
| `AWS_ACCESS_KEY_ID` | Deploy IAM user key (Lambda, SQS, DynamoDB, SSM, S3, IAM roles, CloudWatch) |
| `AWS_SECRET_ACCESS_KEY` | Secret key of that user |
| `AWS_REGION` | For example `ap-south-1` |
| `SITE_BUCKET` | Portfolio bucket name (the one that serves yashchhikara.com) |
| `TF_STATE_BUCKET` | Private bucket for Terraform state, for example `yash-strava-sync-tfstate` |
| `STRAVA_CLIENT_ID` | From the Strava API app |
| `STRAVA_CLIENT_SECRET` | From the Strava API app |
| `STRAVA_REFRESH_TOKEN` | From `scripts/strava_oauth.py` |
| `STRAVA_ATHLETE_ID` | `63952679` |
| `STRAVA_VERIFY_TOKEN` | Any random string, shared with the webhook handshake |

Then run **Deploy** (Actions → Deploy → Run workflow) with **reconcile = true** the first time. That creates the AWS resources, registers the Strava webhook subscription against the Function URL, and backfills every existing Strava activity into DynamoDB before writing the first `strava.json`.

After that:

- New, edited or deleted activities arrive through the webhook within seconds.
- To reload everything from Strava, run **Deploy** again with **reconcile = true**, or:

```bash
aws lambda invoke --function-name strava-sync-worker --payload '{}' --cli-binary-format raw-in-base64-out out.json
```

- To reset the Strava connection, run `scripts/strava_oauth.py` again and update the `STRAVA_REFRESH_TOKEN` secret. Terraform does not overwrite a rotated refresh token.
