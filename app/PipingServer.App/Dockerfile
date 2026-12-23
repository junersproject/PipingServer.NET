FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
EXPOSE 8080

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ["Directory.Build.props", "."]
COPY ["Directory.Build.targets", "."]
COPY ["src/Directory.Build.props", "src/"]
COPY ["src/Directory.Build.targets", "src/"]
COPY ["app/Directory.Build.props", "app/"]
COPY ["app/Directory.Build.targets", "app/"]
COPY ["app/PipingServer.App/PipingServer.App.csproj", "app/PipingServer.App/"]
COPY ["src/PipingServer.Core.Abstract/PipingServer.Core.Abstract.csproj", "src/PipingServer.Core.Abstract/"]
COPY ["src/PipingServer.Core/PipingServer.Core.csproj", "src/PipingServer.Core/"]
COPY ["src/PipingServer.Mvc/PipingServer.Mvc.csproj", "src/PipingServer.Mvc/"]
COPY ["src/PipingServer.Mvc.Binding/PipingServer.Mvc.Binding.csproj", "src/PipingServer.Mvc.Binding/"]
COPY ["src/PipingServer.Mvc.Commands/PipingServer.Mvc.Commands.csproj", "src/PipingServer.Mvc.Commands/"]
COPY ["src/PipingServer.Mvc.Converters/PipingServer.Mvc.Converters.csproj", "src/PipingServer.Mvc.Converters/"]
COPY ["src/PipingServer.Mvc.Extensions/PipingServer.Mvc.Extensions.csproj", "src/PipingServer.Mvc.Extensions/"]
COPY ["src/PipingServer.Mvc.Pipe/PipingServer.Mvc.Pipe.csproj", "src/PipingServer.Mvc.Pipe/"]
RUN dotnet restore "app/PipingServer.App/PipingServer.App.csproj"
COPY . .
WORKDIR "/src/app/PipingServer.App"
RUN dotnet publish "PipingServer.App.csproj" -c Release --no-restore -o /app/publish

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "PipingServer.App.dll"]
