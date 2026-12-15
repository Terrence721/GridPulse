# Build context: the repository root. The .NET services reference the sibling
# ServiceDefaults and Shared projects via relative ProjectReferences, which a
# per-service context directory can't satisfy, so these builds COPY from the
# root context (see src/grid-ops-console/Dockerfile, which does the same).
#
# MeterSimulator is a Worker service, but it references the ServiceDefaults
# project, which pulls in the Microsoft.AspNetCore.App shared framework - so
# the runtime image is the ASP.NET one, not the plain dotnet runtime. The
# Data\*.json embedded resources are picked up because the full project dir
# is copied above.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /

# Cacheable layer: copy just the project files so `dotnet restore` is re-run
# only when a csproj (or its transitive project refs) actually changes.
COPY src/MeterSimulator/GridPulse.MeterSimulator.csproj src/MeterSimulator/
COPY src/ServiceDefaults/GridPulse.ServiceDefaults.csproj src/ServiceDefaults/
COPY src/Shared/GridPulse.Shared.csproj src/Shared/
RUN dotnet restore src/MeterSimulator/GridPulse.MeterSimulator.csproj

# Copy the full source for the service and its referenced shared projects,
# then publish. bin/ and obj/ are excluded via the root .dockerignore.
COPY src/MeterSimulator/ src/MeterSimulator/
COPY src/ServiceDefaults/ src/ServiceDefaults/
COPY src/Shared/ src/Shared/
RUN dotnet publish src/MeterSimulator/GridPulse.MeterSimulator.csproj -c Release -o /app/publish /p:TargetFramework=net11.0

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS production
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 80
ENTRYPOINT ["dotnet", "GridPulse.MeterSimulator.dll"]
