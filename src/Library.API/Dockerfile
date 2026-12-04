FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/Library.Domain/Library.Domain.csproj", "src/Library.Domain/"]
COPY ["src/Library.Infrastructure/Library.Infrastructure.csproj", "src/Library.Infrastructure/"]
COPY ["src/Library.API/Library.API.csproj", "src/Library.API/"]
RUN dotnet restore "src/Library.API/Library.API.csproj"

COPY src/Library.Domain/ src/Library.Domain/
COPY src/Library.Infrastructure/ src/Library.Infrastructure/
COPY src/Library.API/ src/Library.API/
RUN dotnet publish "src/Library.API/Library.API.csproj" -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:5000
EXPOSE 5000
ENTRYPOINT ["dotnet", "Library.API.dll"]
