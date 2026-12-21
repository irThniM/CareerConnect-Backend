# CareerConnect Backend

ASP.NET Core 8 API using Entity Framework Core with PostgreSQL on Neon.

## Project layout

- `CareerConnect.Api`: the only runnable host; controllers, HTTP pipeline, Swagger, and dependency registration.
- `CareerConnect.Application`: use-case contracts, request/response DTOs, and application services/interfaces.
- `CareerConnect.Domain`: entities, enums, and domain helpers.
- `CareerConnect.Infrastructure`: database access, service implementations, and external integrations.

## Run locally

Configure `ConnectionStrings:DefaultConnection`, `JwtSettings:Key`, and the required email/Cloudinary settings with .NET User Secrets or environment variables. Keep credentials out of tracked configuration files.

Cloudinary uses `CloudinarySettings:CloudName`, `CloudinarySettings:ApiKey` and
`CloudinarySettings:ApiSecret`. These values are now kept in the API project's
User Secrets on the development machine, with empty placeholders in
`appsettings.json`. Production must supply the corresponding environment variables
(`CloudinarySettings__CloudName`, `CloudinarySettings__ApiKey`,
`CloudinarySettings__ApiSecret`); development User Secrets are not deployed.

Matching uses the trained TF-IDF + SVD model bundled with the backend. CV analysis
compares saved profile skills with the job requirements and cites the source text.
CV import reads PDF/DOCX text locally. Scanned pages use Tesseract with `vie`
language data. On Windows, the default path is `C:\Program Files\Tesseract-OCR\tesseract.exe`.
Set `TESSERACT_EXECUTABLE_PATH` for another installation. The Docker image
includes Tesseract. Portrait detection uses the bundled YuNet model, and avatar
storage uses Cloudinary.

See [how matching works](docs/MATCHING-EXPLANATION.md) and
[how to reproduce the embedding model](tools/RecruitmentRanking/README.md#embedding-for-candidates-and-jobs).

```bash
dotnet run --project CareerConnect.Api
```

Demo postings renew automatically in the Development environment. A hosted demo can opt in with `DemoJobs__AutoRenew=true`. Only postings under companies marked as demo are eligible.

## Database migrations

Run Entity Framework commands with `CareerConnect.Api` as the startup project and `CareerConnect.Infrastructure` as the migrations project. The database context is `AppDbContext`.

The unified employer profile requires the `20261110120000_AddCompanyLogo` migration before starting the updated API. See [employer profile setup and manual checklist](docs/COMPANY-PROFILE.md).

The shared career feed requires `20261118182449_AddCareerFeed`. In Visual Studio Package Manager Console, apply pending migrations with:

```powershell
Update-Database -Project CareerConnect.Infrastructure -StartupProject CareerConnect.Api -Context AppDbContext
```

Check that the configured connection points at the intended database before running the command. The feed stores posts, comments, likes and private bookmarks. Applicant job bookmarks are stored in the browser and do not use this migration.

The in-app inbox requires `20261119121212_AddInAppNotifications`. Apply it before enabling application submission, employer replies, and bulk notices on the updated API. Admin notices are delivered in-app and appear in the sender's inbox with the number of recipient accounts.

Recruitment chat requires `20261212065720_AddRecruitmentChat`. To try it, open an active job using a candidate account, select **Nhắn nhà tuyển dụng** and send a message. The verified employer can reply from **Tin nhắn tuyển dụng** in the dashboard. The conversation is shared by active members of that company. PostgreSQL stores the history and the API sends refresh events over SSE. Events are immediate within one API process. If requests reach different processes, reconnecting reloads the saved history.

See [password recovery setup](docs/PASSWORD-RECOVERY.md) for the `AddPasswordResetGrants` migration and reset email configuration.

Apply `20261128085111_AddLocalEmbeddings` before starting the updated API.
Existing job and candidate records are indexed in batches when the API runs.
For the configured Neon database, the demo tool also accepts
`--check-local-embeddings` and `--refresh-local-embeddings`.

## Offline checks

```powershell
dotnet build tests/CareerConnect.Auth.RegressionTests/CareerConnect.Auth.RegressionTests.csproj -m:1
dotnet tests/CareerConnect.Auth.RegressionTests/bin/Debug/net8.0/CareerConnect.Auth.RegressionTests.dll
```

The console runner covers authentication, candidate OTP, job publication, contact visibility and retired workflow guards, plus retained interview-service regressions. It uses fake email/account readers and intercepted Npgsql commands, so it does not start the API host, seed a database, send email or call external services. Live PostgreSQL concurrency and browser flows require a separate smoke test.

See [the defense demo](docs/demo-goi-y-ung-vien.md) for the current invitation, interview and hiring flow, and the isolated PostgreSQL integration check.

See [the 14 November review](docs/REVIEW-2026-11-14.md) for fixed concurrency issues,
configuration handling, validation results and remaining follow-up work.
