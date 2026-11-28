FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Shared/Shared.csproj Shared/
COPY Master/Master.csproj Master/
RUN dotnet restore Master/Master.csproj
COPY Shared/ Shared/
COPY Master/ Master/
RUN dotnet publish Master/Master.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
ENTRYPOINT ["dotnet", "Master.dll"]
