#!/usr/bin/env bats

setup() {
    local debian="$BATS_TEST_DIRNAME/../ReleaseBuilder/Resources/debian"
    cd "$BATS_TEST_TMPDIR"
    # Isolate the host's defaults and simulate a running systemd even in CI.
    mkdir systemd
    for script in postinst prerm; do
        sed 's|/etc/default/|./defaults/|g; s|/run/systemd/system|./systemd|g' \
            "$debian/$script-agent" > "$script"
    done
    for command in systemctl deb-systemd-invoke; do
        printf '%s\n' '#!/bin/sh' 'echo "${0##*/} $*" >> calls' > "$command"
        chmod +x "$command"
    done
    export PATH="$PWD:$PATH"
    touch calls
}

@test "a fresh agent install enables the unit and requests a policy-aware start" {
    sh postinst configure ""
    [ "$(grep -vx 'systemctl daemon-reload' calls)" = "systemctl --no-reload enable duplicati-agent
deb-systemd-invoke start duplicati-agent.service" ]
}

@test "agent upgrades and reinstalls leave enablement alone and delegate restart to Debian" {
    for version in 2.4.1.2 2.4.2.2; do
        : > calls
        sh prerm upgrade 2.4.2.2
        # The agent is stopped before dpkg replaces its files.
        [ "$(cat calls)" = "deb-systemd-invoke stop duplicati-agent.service" ]
        : > calls
        sh postinst configure "$version"
        # The helper checks policy and skips disabled, inactive units.
        [ "$(grep -vx 'systemctl daemon-reload' calls)" = "deb-systemd-invoke restart duplicati-agent.service" ]
    done
}

@test "a downgrade stops the agent, as the postinst of an older package does not restart it" {
    sh prerm upgrade 2.4.1.2
    [ "$(cat calls)" = "deb-systemd-invoke stop duplicati-agent.service" ]
}

@test "a rolled back upgrade or removal starts the agent that the prerm stopped" {
    for action in abort-upgrade abort-deconfigure abort-remove; do
        : > calls
        sh postinst "$action" 2.4.2.2
        [ "$(grep -vx 'systemctl daemon-reload' calls)" = "deb-systemd-invoke start duplicati-agent.service" ]
    done
}

@test "agent removal requests a policy-aware stop" {
    sh prerm remove
    [ "$(cat calls)" = "deb-systemd-invoke stop duplicati-agent.service" ]
}
