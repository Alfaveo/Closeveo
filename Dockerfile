FROM mcr.microsoft.com/dotnet/sdk:10.0 AS tools
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 HOME=/home/app PATH="/home/app/.jetveo/bin:${PATH}"
WORKDIR /workspace
RUN chown app:app /workspace
USER app
RUN curl -fsSL --retry 3 https://sdk.jetveo.io/install.sh -o /tmp/install.sh && JV_VERSION=0.26.0 sh /tmp/install.sh && jv sdk install 0.43.0
FROM tools AS demo
COPY --chown=app:app app/ app/
RUN jv --project app dev demo.jvinstance --no-start
EXPOSE 8180
CMD ["jv","--project","app","dev","demo.jvinstance","--no-build"]
