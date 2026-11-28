IDistributedApplicationBuilder builder = DistributedApplication.CreateBuilder(args);

IResourceBuilder<DekafKafkaServerResource> kafka = builder.AddDekafKafka("messaging");
builder.AddDekafSchemaRegistry("schema-registry", kafka);

builder.Build().Run();
