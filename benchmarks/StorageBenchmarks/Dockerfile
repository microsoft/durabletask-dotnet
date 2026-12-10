FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app
COPY publish/ .
ENTRYPOINT ["dotnet", "StorageBenchmarks.dll"]
