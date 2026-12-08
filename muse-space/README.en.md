# MuseSpace Backend

[中文](README.md)

The MuseSpace backend runs on ASP.NET Core and .NET 10. It manages writing projects, chapter workflows, story context, and model calls. PostgreSQL stores application data and Hangfire jobs, pgvector supports source-text retrieval, and SignalR delivers progress updates.

## Getting started

- [Local development setup](docs/GettingStarted.md) covers database initialization, JWT, model configuration, and startup.
- [Web writing quickstart](docs/WorkflowGuide.md) shows how to write and export a first chapter.
- [Chapter draft API and troubleshooting](docs/plan/RE/02-DraftGenerationUserGuide.md) documents generation, revision, adoption, and batch operations.
- [Deployment documentation](docs/deployment/README.md) covers server setup and releases.

## Code map

| Project | Responsibility |
| --- | --- |
| [`MuseSpace.Api`](src/MuseSpace.Api) | HTTP controllers, authentication, dependency registration, SignalR, and the Hangfire host. |
| [`MuseSpace.Application`](src/MuseSpace.Application) | Application services, workflow contracts, and repository interfaces. |
| [`MuseSpace.Domain`](src/MuseSpace.Domain) | Projects, outlines, chapters, characters, and story memory. |
| [`MuseSpace.Infrastructure`](src/MuseSpace.Infrastructure) | EF Core, model clients, file storage, jobs, and chapter drafting. |
| [`MuseSpace.Contracts`](src/MuseSpace.Contracts) | API request and response types. |

Start at [`Program.cs`](src/MuseSpace.Api/Program.cs) for startup. The web chapter generator queues [`ChapterDraftJob`](src/MuseSpace.Infrastructure/Jobs/ChapterDraftJob.cs), which runs [`DraftPipeline`](src/MuseSpace.Infrastructure/Drafting/DraftPipeline.cs). See the [documentation index](docs/README.md) for development references and historical plans.

## License

The project is intended for learning and discussion. See [LICENSE](LICENSE).
