FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/Library.WebClient/Library.WebClient.csproj", "src/Library.WebClient/"]
RUN dotnet restore "src/Library.WebClient/Library.WebClient.csproj"

COPY src/Library.WebClient/ src/Library.WebClient/
RUN dotnet publish "src/Library.WebClient/Library.WebClient.csproj" -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Library.WebClient.dll"]
