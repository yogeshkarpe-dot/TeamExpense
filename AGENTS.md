# Agent Working Rules

This repository is a timeboxed (4-hour) technical interview assignment: **Team Expense API** (.NET 10, EF Core 10, SQLite). Prioritize correctness, simplicity, maintainability, and code the author can explain line by line.

## Mandatory Rules

1. **Read `ASSIGNMENT.md` before implementing features.** Verify every requirement against [ASSIGNMENT.md](ASSIGNMENT.md), [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md), and [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).
2. **Implement only the requested task.** Do not add unrequested features, speculative endpoints, or premature generalizations.
3. **Avoid unnecessary abstractions and dependencies.** Use one API project (`src/TeamExpense.Api`) and one test project (`tests/TeamExpense.Tests`) with clean folder/service separation. Rely on built-in ASP.NET Core, EF Core, and .NET libraries.
4. **Never trust client-supplied company or role values.** Always derive `CompanyId`, `UserId`, and permissions/roles server-side from the authenticated API-key identity (`ClaimsPrincipal` / scoped `ITenantContext`).
5. **Use asynchronous APIs and cancellation tokens.** Pass `CancellationToken` through controllers, services, EF Core queries/saves, and background workers (`ToListAsync`, `FirstOrDefaultAsync`, `SaveChangesAsync`, `ExecuteDeleteAsync`, etc.).
6. **Never hide business errors as successful responses.** Reject invalid state transitions, self-approval, unauthorized actions, and validation failures with proper HTTP status codes (`400`, `401`, `403`, `404`, `409`) and `ProblemDetails` via `IExceptionHandler` / controller responses.
7. **Never disable validation to fix failing tests.** Fix the root cause in code, schema, or test setup instead of weakening assertions, model validation, auth checks, or query filters.
8. **Never claim tests passed unless executed.** Run `dotnet test` after the final edit and report only the exact observed results.
9. **Do not introduce paid services.** Use SQLite, `IMemoryCache`, local logging, and (if implementing the optional bonus) a local/mock category suggester.
10. **Do not push to GitHub without explicit user instruction.** Local commits or pushes must not be run unless the user asks.
11. **Explain important decisions in simple language.** Keep code comments, docs, and summaries clear and interview-ready.
12. **Update `docs/TASKS.md` after each verified milestone.** Check off completed tasks only after building/testing the milestone.

## Technical Guardrails

- **Multi-tenancy:** Enforce `CompanyId` isolation with a scoped tenant context and EF Core global query filters. Bypass filters (`IgnoreQueryFilters()`) only in strictly justified system contexts (e.g., outbox background worker or verified payment webhook resolution) and document why.
- **Money:** Persist amounts as integer minor units (`long AmountMinorUnits`, e.g., cents). Never use `float` or `double` for money.
- **Concurrency:** Use an explicit EF Core concurrency token on `Expense` for state transitions (`Approve`, `Reject`, `MarkPaid`) and map `DbUpdateConcurrencyException` to `409 Conflict`.
- **Testing:** Test against a real relational SQLite database via `WebApplicationFactory`—never EF Core's `InMemory` provider.

