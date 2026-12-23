FROM debian:latest

ARG TARGETARCH
ARG TARGETVARIANT

RUN apt update -y && \
    apt install -y libssl3t64 ca-certificates libicu76 libgssapi-krb5-2 gnupg tini curl unzip && \
    apt-get clean && \
    rm -rf /var/lib/apt/lists/*

RUN case "${TARGETARCH}" in \
        "amd64")  RCLONE_ARCH="amd64" ;; \
        "arm64")  RCLONE_ARCH="arm64" ;; \
        "arm") \
            case "${TARGETVARIANT}" in \
                "v6") RCLONE_ARCH="arm-v6" ;; \
                "v7") RCLONE_ARCH="arm-v7" ;; \
                *)    RCLONE_ARCH="arm" ;; \
            esac ;; \
        "386")    RCLONE_ARCH="386" ;; \
        *)        RCLONE_ARCH="${TARGETARCH}" ;; \
    esac && \
    curl -fsSL "https://downloads.rclone.org/rclone-current-linux-${RCLONE_ARCH}.zip" -o /tmp/rclone.zip && \
    unzip -q /tmp/rclone.zip -d /tmp && \
    cp /tmp/rclone-*/rclone /usr/bin/rclone && \
    chmod +x /usr/bin/rclone && \
    rm -rf /tmp/rclone*

# Install the PostgreSQL client programs, which the PostgreSQL source runs.
# Duplicati only uses programs of the same major version as the server, so install every version it supports.
# PostgreSQL has no packages for 32 bit ARM, so that image only gets the version from Debian.
RUN case "${TARGETARCH}" in \
        "amd64"|"arm64") \
            . /etc/os-release && \
            curl -fsSL "https://www.postgresql.org/media/keys/ACCC4CF8.asc" -o /usr/share/keyrings/postgresql.asc && \
            echo "deb [signed-by=/usr/share/keyrings/postgresql.asc] https://apt.postgresql.org/pub/repos/apt ${VERSION_CODENAME}-pgdg main" > /etc/apt/sources.list.d/postgresql.list && \
            PG_CLIENTS="postgresql-client-14 postgresql-client-15 postgresql-client-16 postgresql-client-17 postgresql-client-18 postgresql-client-19" ;; \
        *)  PG_CLIENTS="postgresql-client" ;; \
    esac && \
    apt update -y && \
    apt install -y --no-install-recommends ${PG_CLIENTS} && \
    apt-get clean && \
    rm -rf /var/lib/apt/lists/*

ENTRYPOINT [ "/usr/bin/tini", "--", "/run-as-user.sh" ]

ENV XDG_CONFIG_HOME=/data
VOLUME /data

# Pass Duplicati version/channel as build arguments (not used by Duplicati itself)
ARG CHANNEL=
ARG VERSION=
ENV DUPLICATI_CHANNEL=${CHANNEL}
ENV DUPLICATI_VERSION=${VERSION}

# Configure web interface and port
ENV DUPLICATI__WEBSERVICE_PORT=8200
ENV DUPLICATI__WEBSERVICE_INTERFACE=any

# Copy in the Duplicati binaries for the target architecture
ARG TARGETARCH
COPY ./${TARGETARCH} /opt/duplicati
COPY run-as-user.sh /run-as-user.sh
RUN chmod +x /run-as-user.sh

# Set the PATH to include the Duplicati binaries
ENV PATH="/opt/duplicati:${PATH}"

EXPOSE 8200
CMD ["duplicati-server"]
