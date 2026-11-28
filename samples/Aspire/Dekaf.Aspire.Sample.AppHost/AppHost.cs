IDistributedApplicationBuilder builder = DistributedApplication.CreateBuilder(args);

IResourceBuilder<DekafKafkaServerResource> kafka = builder.AddDekafKafka("messaging")
    .WithKafkaUI();

IResourceBuilder<DekafSchemaRegistryResource> registry = builder.AddDekafSchemaRegistry("schema-registry", kafka);

builder.AddDotnetProject("api", "../Dekaf.Aspire.Sample.ApiService/Dekaf.Aspire.Sample.ApiService.csproj")
    .WithHttpHealthCheck("/health")
    .WithReference(kafka)
    .WithReference(registry)
    .WaitFor(kafka)
    .WaitFor(registry);

builder.Build().Run();
