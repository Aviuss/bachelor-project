FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Shared/Shared.csproj Shared/
COPY Agent/Agent.csproj Agent/
RUN dotnet restore Agent/Agent.csproj
COPY Shared/ Shared/
COPY Agent/ Agent/
RUN dotnet publish Agent/Agent.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /out .
ENTRYPOINT ["dotnet", "Agent.dll"]
