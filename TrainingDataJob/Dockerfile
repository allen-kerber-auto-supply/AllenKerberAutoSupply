FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY TrainingDataJob/TrainingDataJob.csproj TrainingDataJob/
RUN dotnet restore TrainingDataJob/TrainingDataJob.csproj

COPY TrainingDataJob/*.cs TrainingDataJob/
RUN dotnet publish TrainingDataJob/TrainingDataJob.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime:11.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "TrainingDataJob.dll"]
