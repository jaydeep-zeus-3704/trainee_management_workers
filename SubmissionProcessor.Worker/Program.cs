using Microsoft.EntityFrameworkCore;
using SubmissionProcessor.Worker;
using trainee_management.Database;
using DotNetEnv;
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<Worker>();

Env.Load();
string connectionString =Environment.GetEnvironmentVariable("ConnectionString")!;
builder.Services.AddDbContext<AppDBContext>(options => options.UseMySql(connectionString, ServerVersion.AutoDetect(connectionString)));
var host = builder.Build();
host.Run();
