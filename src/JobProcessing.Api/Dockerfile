FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY distributed-job-queue-dotnet.slnx ./
COPY src/JobProcessing.Core/JobProcessing.Core.csproj src/JobProcessing.Core/
COPY src/JobProcessing.Infrastructure/JobProcessing.Infrastructure.csproj src/JobProcessing.Infrastructure/
COPY src/JobProcessing.Api/JobProcessing.Api.csproj src/JobProcessing.Api/
RUN dotnet restore src/JobProcessing.Api/JobProcessing.Api.csproj
COPY src/ src/
RUN dotnet publish src/JobProcessing.Api/JobProcessing.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
RUN mkdir -p /app/keys && chown $APP_UID /app/keys
USER $APP_UID
ENTRYPOINT ["dotnet", "JobProcessing.Api.dll"]
