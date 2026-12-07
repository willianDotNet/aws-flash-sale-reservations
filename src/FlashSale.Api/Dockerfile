FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY aws-flash-sale-reservations.sln .
COPY src/FlashSale.Domain/FlashSale.Domain.csproj src/FlashSale.Domain/
COPY src/FlashSale.Lambda/FlashSale.Lambda.csproj src/FlashSale.Lambda/
COPY src/FlashSale.Api/FlashSale.Api.csproj src/FlashSale.Api/
RUN dotnet restore src/FlashSale.Api/FlashSale.Api.csproj
COPY src/ src/
RUN dotnet publish src/FlashSale.Api/FlashSale.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 8080
ENTRYPOINT ["dotnet", "FlashSale.Api.dll"]
