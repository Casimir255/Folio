FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Build for the machine the image will run on (amd64 or arm64) only. Without this the image also carries the
# AI libraries for Windows, macOS, Android and iOS: 585 MB instead of 175 MB.
ARG TARGETARCH
COPY src/Folio.Web/Folio.Web.csproj src/Folio.Web/
RUN dotnet restore src/Folio.Web/Folio.Web.csproj -a ${TARGETARCH:-$(dpkg --print-architecture)}
COPY src/ src/
RUN dotnet publish src/Folio.Web/Folio.Web.csproj -c Release -o /app --no-restore --self-contained false \
    -a ${TARGETARCH:-$(dpkg --print-architecture)}

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# libgomp: the local AI model (llama.cpp) uses OpenMP threads.
RUN apt-get update && apt-get install -y --no-install-recommends libgomp1 && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data && chown $APP_UID /data
USER $APP_UID
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Folio__DataPath=/data
VOLUME /data
EXPOSE 8080
ENTRYPOINT ["dotnet", "Folio.Web.dll"]
