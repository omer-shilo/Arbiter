using Arbiter.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.AddArbiterComponents();

var app = builder.Build();
await app.InitializeArbiterAsync();
app.MapArbiterEndpoints();

await app.RunAsync();

public partial class Program { }
