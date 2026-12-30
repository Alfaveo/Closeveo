# Closeveo

Closeveo is a B2B sales CRM built with [Jetveo](https://jetveo.io/). Track an inquiry, manage a deal and plan a follow-up with the people at a customer company. This repository contains the English application source and a small fictional workspace.

## Try it with Docker

Use Docker with Linux containers and the Compose plugin. The first build downloads the .NET image, Jetveo tools and NuGet dependencies. No external service credentials are needed for the demo.

```sh
git clone https://github.com/Alfaveo/Closeveo.git
cd Closeveo
docker compose up --build
```

Open [http://localhost:8180](http://localhost:8180) once the server starts. Sign in as **demo@example.com** with password **demo**.

| Open | Look for |
| --- | --- |
| Dashboard | My day in Demo Workshop |
| Inquiries | Sample labels |
| Deals | Warehouse printers |
| Activities | Confirm label size, a call for the deal |
| Companies and Contacts | Example Packaging and Casey Example |

The [seed](app/demo.jvinstance) also creates a product, a price tier and an inquiry source. All example records are fictional. Outbound email is disabled in this instance.

**Local use only.** Docker publishes the port on loopback. Keep the public demo password on your development machine, use disposable data and leave real integrations disconnected. Do not expose this instance through a public proxy.

Stop with Ctrl+C. To discard the demo database and documents and start over, remove the container and recreate it. There are no host data mounts.

```sh
docker compose down
docker compose up
```

## Develop with the Jetveo CLI

Install the .NET 10 SDK and the Jetveo CLI using the official [PowerShell installer](https://sdk.jetveo.io/install.ps1) or [shell installer](https://sdk.jetveo.io/install.sh). The Dockerfile uses CLI 0.26.0. Run the following in the repository root with port 8180 free. Stop the Docker demo first if it is running.

```sh
jv sdk install 0.43.0
jv --project app validate
jv --project app dev demo.jvinstance
```

Open the same URL. Select **Demo Owner** if Jetveo shows a test user picker. If prompted for credentials, use the email and password above. Stop with Ctrl+C. To **delete this local instance's database and document storage** and rerun the seed, use `jv --project app dev demo.jvinstance --fresh`.

### Where to start

- [Project](app/Closeveo.jvproj) sets the SDK version, navigation, permissions and package references. [The lock file](app/Closeveo.jvlock) pins resolved packages.
- [Entities](app/src/entities), [list pages](app/src/listPages), [detail pages](app/src/entityPages) and [commands](app/src/commands) define the data model and UI.
- [Custom code](app/src/customcode) implements sales logic. [The initial migration](app/src/migrations/initial.jvmigration) creates the schema for a new database.
- [Local instance](app/demo.jvinstance) defines the test user and seed. Change a sample record here and reset the demo to see your edit. For Docker, rebuild with `docker compose up --build`.

### Integration boundaries

The sample runs without a hosted account, mail server, calendar, telephony or AI provider. Features that call third parties require separate configuration and credentials. Keep secrets outside Git. FlowERP, FaktApp and Makej adapters depend on separate partner client libraries. Their source is guarded by `PARTNER_CLIENTS` and those adapters are disabled in this build.

The Compose file is a disposable development setup. Production deployment requires separate identity, secrets, storage, backup and network configuration.

## License

The Closeveo application source is licensed under the [Apache License, Version 2.0](LICENSE). Jetveo, .NET and packages downloaded during the build are separate dependencies distributed under their own licenses.
