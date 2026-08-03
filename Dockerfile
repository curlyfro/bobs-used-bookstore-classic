# ─────────────────────────────────────────────────────────────────────────────
# Stage 1 – Build
# ─────────────────────────────────────────────────────────────────────────────
FROM public.ecr.aws/amazonlinux/amazonlinux:2023 AS build

RUN dnf update -y && \
    dnf install -y dotnet-sdk-10.0 findutils && \
    dnf clean all

WORKDIR /src

# Restore dependencies (layer-cache friendly)
COPY app/Bookstore.Common/Bookstore.Common.csproj app/Bookstore.Common/
COPY app/Bookstore.Domain/Bookstore.Domain.csproj app/Bookstore.Domain/
COPY app/Bookstore.Data/Bookstore.Data.csproj app/Bookstore.Data/
COPY app/Bookstore.Web/Bookstore.Web.csproj app/Bookstore.Web/

RUN dotnet restore app/Bookstore.Web/Bookstore.Web.csproj

# Copy the rest of the source and publish
COPY app/ app/

RUN dotnet publish app/Bookstore.Web/Bookstore.Web.csproj \
        -c Release \
        -o /app/publish \
        --no-restore

# ─────────────────────────────────────────────────────────────────────────────
# Stage 2 – Runtime
# ─────────────────────────────────────────────────────────────────────────────
FROM public.ecr.aws/amazonlinux/amazonlinux:2023 AS runtime

RUN dnf update -y && \
    dnf install -y aspnetcore-runtime-10.0 findutils shadow-utils && \
    dnf clean all

# Create non-root user
RUN groupadd -r appuser && useradd -r -g appuser appuser

WORKDIR /app

COPY --chown=appuser:appuser --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

USER appuser

ENTRYPOINT ["dotnet", "Bookstore.Web.dll"]
