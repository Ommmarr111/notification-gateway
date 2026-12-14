var builder = WebApplication.CreateBuilder(args);

var app = builder.Build();

// Liveness only. Readiness (Postgres reachable) arrives with the Infrastructure PR.
app.MapGet("/health/live", () => Results.Ok());

app.Run();
