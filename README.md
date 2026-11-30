# CleanAPIs (.NET 9)

Solution layout: Domain, Application, Infrastructure, Web MVC, Gateway, and SQL schema. All stored financial values and calculations are Rial (`decimal`); only the Razor wallet display converts to Toman. Web styles use plain CSS with OKLCH variables.

## Setup (Windows / IIS)
1. Install .NET 9 Hosting Bundle, SQL Server 2019+, Redis 7. Apply `database/001_InitialSchema.sql` to a clean database.
2. Set `ConnectionStrings__DefaultConnection`, `ConnectionStrings__Redis`, `Upstream__ApiKey`, `ZarinPal__MerchantId`, and `ZarinPal__CallbackUrl` using IIS/environment or a secret store. Never use sample secrets.
3. `dotnet restore CleanAPIs.sln`; publish `CleanAPIs.Web` and `CleanAPIs.Gateway` separately. Host each in a separate IIS site with No Managed Code app pools and TLS.
4. Provision an administrator securely in SQL with a BCrypt hash; do not ship default credentials.

## Included functionality
EF Core SQL Server models/repositories, BCrypt API keys (one-time raw key display), Redis JSON cache service, ZarinPal v4 request/verify, SQL wallet row locking with UPDLOCK, decimal token costing, MVC panel, and HTTP streaming-capable proxy response forwarding (including SSE body bytes).

## Operational scope / production caveat
This generated baseline is not payment/billing certified. Before accepting real money or traffic, wire an atomic wallet credit to successful payment verification (same DB transaction plus idempotency), implement complete Gateway reservation/usage settlement and model pricing/usage parsing (including stream usage), review account/authorization/CSRF behavior and run concurrency, replay, failure-recovery, and security tests. ZarinPal callback endpoint and MVC top-up UX must be completed for a fully usable payment journey. Verify package restore/build on target Windows .NET 9 environment; appsettings secrets are intentionally unset.
