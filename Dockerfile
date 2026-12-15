# distroless Debian 13 (glibc) base: globalization invariant mode comes from the project (InvariantGlobalization, no ICU shipped) and no timezone APIs are used (no tzdata needed)
FROM gcr.io/distroless/cc-debian13@sha256:d3060f1f46d2e4b2e11b5dfc1244df4402ec9f3e3cc2ecca5eae6bd1ee76890a

WORKDIR /usr/src/app

# Bundle App Source
COPY BuildBot .
COPY appsettings.json .

# Keep the uid/gid used by earlier images so existing volumes stay writable
USER 1654:1654

# Fail the image build, rather than production, if the binary cannot start in this runtime base
RUN [ "/usr/src/app/BuildBot", "--self-test" ]

EXPOSE 8080
ENTRYPOINT [ "/usr/src/app/BuildBot" ]

# Perform a healthcheck.  note that ECS ignores this, so this is for local development
HEALTHCHECK --interval=5s --timeout=2s --retries=3 --start-period=5s CMD [ "/usr/src/app/BuildBot", "--health-check", "http://127.0.0.1:8080/ping?source=docker" ]
