# Build context: the repository root. The .NET services reference the sibling
# ServiceDefaults and Shared projects via relative ProjectReferences, which a
# per-service context directory can't satisfy, so these builds COPY from the
# root context (see src/grid-ops-console/Dockerfile, which does the same).
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /

# Cacheable layer: copy just the project files so `dotnet restore` is re-run
# only when a csproj (or its transitive project refs) actually changes.
COPY src/CustomerBillingGateway/GridPulse.CustomerBillingGateway.csproj src/CustomerBillingGateway/
COPY src/ServiceDefaults/GridPulse.ServiceDefaults.csproj src/ServiceDefaults/
COPY src/Shared/GridPulse.Shared.csproj src/Shared/
RUN dotnet restore src/CustomerBillingGateway/GridPulse.CustomerBillingGateway.csproj

# Copy the full source for the service and its referenced shared projects,
# then publish. bin/ and obj/ are excluded via the root .dockerignore.
COPY src/CustomerBillingGateway/ src/CustomerBillingGateway/
COPY src/ServiceDefaults/ src/ServiceDefaults/
COPY src/Shared/ src/Shared/
RUN dotnet publish src/CustomerBillingGateway/GridPulse.CustomerBillingGateway.csproj -c Release -o /app/publish /p:TargetFramework=net11.0

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS production
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_HTTP_PORTS=80
EXPOSE 80
ENTRYPOINT ["dotnet", "GridPulse.CustomerBillingGateway.dll"]
