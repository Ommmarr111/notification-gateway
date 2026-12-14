var builder = Host.CreateApplicationBuilder(args);

// OutboxDispatcher and EmailNotificationConsumer are registered in the Infrastructure PR,
// each behind a Workers:<Name>:Enabled flag so they can be split into separate deployments.

var host = builder.Build();
host.Run();
