# Bob's Used Books Classic — Docker Guide

## Overview

This is an ASP.NET Core MVC application targeting .NET 10.0, containerized on Amazon Linux 2023.
It connects to a SQL Server database and optionally integrates with AWS services (S3, Rekognition,
CloudWatch Logs, SSM Parameter Store, Cognito).

---

## Build

The Docker build context is the **root of the repository**. All `COPY` paths in the Dockerfile are
relative to this directory.

```bash
# From the root of the extracted source archive:
docker build -t bobs-used-bookstore-classic .
```

---

## Run

### Minimal (local mode — no AWS services)

Provide a SQL Server connection string. All `Services/*` settings default to `local`, so no AWS
credentials are required.

```bash
docker run -p 8080:8080 \
  -e "ConnectionStrings__BookstoreDatabaseConnection=Server=<host>;Database=BookStoreClassic;User Id=<user>;Password=<password>;TrustServerCertificate=True;" \
  bobs-used-bookstore-classic
```

The application will be available at http://localhost:8080.

### With AWS services enabled

Set the relevant `Services__*` environment variables to `aws` and supply AWS credentials/region:

```bash
docker run -p 8080:8080 \
  -e "ConnectionStrings__BookstoreDatabaseConnection=Server=<rds-host>;Database=BookStoreClassic;User Id=<user>;Password=<password>;TrustServerCertificate=True;" \
  -e "Services__Authentication=aws" \
  -e "Services__Database=aws" \
  -e "Services__FileService=aws" \
  -e "Services__ImageValidationService=aws" \
  -e "Services__LoggingService=aws" \
  -e "AWS_REGION=us-east-1" \
  bobs-used-bookstore-classic
```

---

## Environment Variables

| Variable | Description | Required |
|---|---|---|
| `ConnectionStrings__BookstoreDatabaseConnection` | SQL Server connection string | ✅ Yes |
| `Services__Authentication` | `local` (cookie) or `aws` (Cognito OIDC) | No (default: `local`) |
| `Services__Database` | `local` (appsettings) or `aws` (SSM-sourced connection string) | No (default: `local`) |
| `Services__FileService` | `local` (wwwroot/Content) or `aws` (S3) | No (default: `local`) |
| `Services__ImageValidationService` | `local` (no-op) or `aws` (Rekognition) | No (default: `local`) |
| `Services__LoggingService` | `local` (console) or `aws` (CloudWatch Logs) | No (default: `local`) |
| `ASPNETCORE_ENVIRONMENT` | ASP.NET Core environment name (e.g., `Production`) | No |

---

## Secrets Management

> ⚠️ **Do not hardcode secrets in environment variables passed on the command line in production.**

For production deployments on AWS, use:
- **ECS**: [Secrets Manager integration for ECS](https://docs.aws.amazon.com/AmazonECS/latest/developerguide/secrets-envvar-secrets-manager.html) — inject secrets as environment variables via the ECS task definition.
- **EKS**: [Secrets Manager or KMS encryption for EKS](https://docs.aws.amazon.com/eks/latest/userguide/security-k8s.html) — mount secrets via the Secrets Store CSI driver or use envelope encryption with KMS.

---

## Exposed Ports

| Port | Protocol | Description |
|---|---|---|
| `8080` | HTTP | ASP.NET Core web application |

---

## Database Notes

- The default `appsettings.json` connection string targets `(localdb)\MSSQLLocalDB`, which is
  Windows-only and **not supported** in Linux containers.
- Always override `ConnectionStrings__BookstoreDatabaseConnection` with a real SQL Server or
  Amazon RDS for SQL Server endpoint when running in a container.
- A database schema initialization script is available at `db-scripts/bobs-used-bookstore-classic-db.sql`.

---

## Multi-Stage Build Summary

| Stage | Base Image | Purpose |
|---|---|---|
| `build` | `public.ecr.aws/amazonlinux/amazonlinux:2023` + `dotnet-sdk-10.0` | Restore, compile, publish |
| `runtime` | `public.ecr.aws/amazonlinux/amazonlinux:2023` + `aspnetcore-runtime-10.0` | Run the published app |
