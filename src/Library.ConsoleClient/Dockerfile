FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/Library.ConsoleClient/Library.ConsoleClient.csproj", "src/Library.ConsoleClient/"]
RUN dotnet restore "src/Library.ConsoleClient/Library.ConsoleClient.csproj"

COPY src/Library.ConsoleClient/ src/Library.ConsoleClient/
RUN dotnet publish "src/Library.ConsoleClient/Library.ConsoleClient.csproj" -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Library.ConsoleClient.dll"]
