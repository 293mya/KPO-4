FROM mcr.microsoft.com/dotnet/sdk:6.0 AS build
WORKDIR /src

COPY ["OrdersService.csproj", "."]
RUN dotnet restore "OrdersService.csproj"

COPY . .
RUN dotnet build "OrdersService.csproj" -c Release -o /app/build

FROM mcr.microsoft.com/dotnet/aspnet:6.0
WORKDIR /app

# Install sqlite3
RUN apt-get update && apt-get install -y sqlite3 && rm -rf /var/lib/apt/lists/*

# Create data directory for SQLite
RUN mkdir -p /app/data

COPY --from=build /app/build .

EXPOSE 5002

ENTRYPOINT ["dotnet", "OrdersService.dll"]
