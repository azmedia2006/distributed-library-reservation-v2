FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/Library.Domain/Library.Domain.csproj", "src/Library.Domain/"]
COPY ["src/Library.Infrastructure/Library.Infrastructure.csproj", "src/Library.Infrastructure/"]
COPY ["src/Library.Worker/Library.Worker.csproj", "src/Library.Worker/"]
RUN dotnet restore "src/Library.Worker/Library.Worker.csproj"

COPY src/Library.Domain/ src/Library.Domain/
COPY src/Library.Infrastructure/ src/Library.Infrastructure/
COPY src/Library.Worker/ src/Library.Worker/
RUN dotnet publish "src/Library.Worker/Library.Worker.csproj" -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Library.Worker.dll"]
