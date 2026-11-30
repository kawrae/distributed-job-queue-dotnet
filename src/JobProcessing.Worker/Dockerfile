FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY distributed-job-queue-dotnet.slnx ./
COPY src/JobProcessing.Core/JobProcessing.Core.csproj src/JobProcessing.Core/
COPY src/JobProcessing.Infrastructure/JobProcessing.Infrastructure.csproj src/JobProcessing.Infrastructure/
COPY src/JobProcessing.Worker/JobProcessing.Worker.csproj src/JobProcessing.Worker/
RUN dotnet restore src/JobProcessing.Worker/JobProcessing.Worker.csproj
COPY src/ src/
RUN dotnet publish src/JobProcessing.Worker/JobProcessing.Worker.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:11.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
USER $APP_UID
ENTRYPOINT ["dotnet", "JobProcessing.Worker.dll"]
