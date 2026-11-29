using JobProcessing.Core;
using JobProcessing.Infrastructure;
using JobProcessing.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddJobInfrastructure(builder.Configuration);
builder.Services.AddSingleton<IJobHandler, EchoJobHandler>();
builder.Services.AddSingleton<IJobHandler, CsvExportHandler>();
builder.Services.AddSingleton<IJobHandler, DemoFailureHandler>();
builder.Services.AddHostedService<JobWorkerService>();
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(45));

var host = builder.Build();
host.Run();
