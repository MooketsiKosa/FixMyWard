# FixMyWard
Community issue reporting prototype (ASP.NET Core, EF Core, SQL Server, Leaflet). Fictional data only.

## Run with Docker (easiest)
1. Install Docker Desktop and unzip the project. Open a terminal in the FixMyWard folder.
2. Copy `.env.example` to `.env` and change both passwords.
3. Run `docker compose up --build`, then open http://localhost:8080

## Run without Docker (Windows)
Install the .NET 10 SDK and SQL Server Express LocalDB, then run
`dotnet run --project src/FixMyWard --environment Development`
Demo password in this mode: Demo123!
For another SQL Server, set the `ConnectionStrings__Default` environment variable.

## Test
`dotnet test tests/FixMyWard.Tests` (needs the .NET 10 SDK and Docker running).
GitHub Actions runs the same command once you push the folder to its own repository.

## Use
- Resident: register, fill in the form, click the map, send. Status updates show on the page.
- Staff: roads@, water@, power@ or waste@demo.za move reports through each status with a note.
- Supervisor: supervisor@demo.za sees all reports and statistics.
- Admin: admin@demo.za changes user roles and departments.
- Health check: /health

## Limits
Notifications appear in the app and server log; no real email is sent. The schema is created with
`EnsureCreated`, not migrations. No HTTPS, account lockout or retention policy, so do not deploy publicly as is.
The public map rounds coordinates to about 100 m.
