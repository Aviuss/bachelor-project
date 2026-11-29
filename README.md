# bachelor-project

## cloning

```
git clone https://github.com/Aviuss/bachelor-project.git
git submodule update --init --recursive
```

## setting up postgres and s3

```
sudo docker compose -f postgresql/docker-compose-only-db.yml up -d
sudo docker compose -f garage_s3/docker-compose-only-s3.yml up -d
```

(see in Master and Agent section)

Turn off docker's:
```
sudo docker compose -f postgresql/docker-compose-only-db.yml down
sudo docker compose -f garage_s3/docker-compose-only-s3.yml down
```

## talking with garage s3

`cd garage_s3`
`alias garage='sudo docker exec -ti s3 /garage'`
`garage status`

more here: https://www.glukhov.org/data-infrastructure/object-storage/garage-quickstart/

## Master

```
cd ./server/Master
set -a; source master.env; set +a
dotnet run
```

### generating token for new machine:

`dotnet run -- add-machine`
or
`docker compose run --rm master add-machine`

## Agent

```
cd ./server/Agent
sudo bash -c 'set -a; source agent.env; set +a; exec dotnet run'
```

```
docker compose --env-file agent.env up -d
```

# Nebula

network: 192.168.139.64/26

192.168.139.64–192.168.139.127, which is 64 addresses
.65–.126, which is 62

"hetzner-1"        : 192.168.139.65/26 (lighthouse)
"tuf-gaming"       : 192.168.139.66/26
"przezroczysty"    : 192.168.139.67/26
"harrypotter-vm-1" : 192.168.139.68/26

CONFIG:
```
nebula-cert sign -name "harrypotter-vm-1" -ip "192.168.139.68/26"
```

```
curl -o config.yml https://raw.githubusercontent.com/slackhq/nebula/master/examples/config.yml
```

```
static_host_map:
  "192.168.139.65": ["49.12.44.71:4243"]
```

```
lighthouse:
  [...]
  hosts:
    - "192.168.139.65"
```

```
relay:
  relays:
    - 192.168.139.65
  [...]
```

```
tun:
  [...]
  dev: nebulabachelor
  [...]
```

```
services:
  nebula:
    container_name: bachelor_project_nebula
    image: nebulaoss/nebula:1.11.1
    network_mode: host
    cap_add:
      - NET_ADMIN
    volumes:
      - ./config.yml:/config/config.yml
      - ./ca.crt:/etc/nebula/ca.crt
      - ./host.crt:/etc/nebula/host.crt
      - ./host.key:/etc/nebula/host.key
    restart: unless-stopped
```
