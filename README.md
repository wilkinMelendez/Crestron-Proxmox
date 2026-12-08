# Crestron Home Driver — Proxmox VE Node

Driver tipo **Crestron Home Extension (`AExtensionDevice` / RAD SDK V1)** para monitorear un nodo **Proxmox VE** y controlar sus **Máquinas Virtuales (QEMU)** y **Contenedores (LXC)** directamente desde las pantallas táctiles y la app de Crestron Home.

## Características

- **Soporte nativo de Cluster y Nodo Individual**:
  - **Modo Cluster (`NodeName` vacío o `*`)**: usa `GET /api2/json/cluster/resources` para agregar métricas de todos los nodos online (`2/3 Nodes Online`), listar **todas las VMs y LXCs de todo el cluster** identificando su nodo (`[VM 108 · pve02] W11`), y enrutar comandos Start/Shutdown/Reboot/Stop al nodo exacto que aloja la VM (incluso tras migraciones).
  - **Modo Nodo Individual (`NodeName` = ej. `pve02`)**: monitorea y controla exclusivamente ese nodo.
- **Integración 100% local sobre HTTPS REST API (`/api2/json`)**:
  - Autenticación segura mediante **API Token** (`PVEAPIToken`), sin sesiones que expiren.
  - Soporte opcional para el certificado TLS autofirmado por defecto de Proxmox (`IgnoreSslErrors = true`).
- **Card / Tile en Crestron Home** (categoría `Utility`):
  - **Room Tile**: muestra VMs/LXCs en ejecución y uso de CPU (ej. `6/8 Running · CPU 14%`) e ícono de alerta en caso de caída o sobrecarga.
  - **Métricas del Nodo**: CPU %, Load Average, RAM usada/total (GiB y %), Uptime y versión de Proxmox VE.
  - **Lista dinámica de VMs y Contenedores (`<listbutton>`)**:
    - Filtra automáticamente las plantillas (`template`).
    - Al seleccionar cualquier VM o contenedor abre su página de detalle con estado, CPU/RAM, uptime y botones **Start**, **Shutdown** (ordenado), **Reboot** y **Force Stop** (con confirmaciones).
  - **Mantenimiento del Nodo**: Actualizar, **Reboot Node** y **Shutdown Node** (con confirmación).
  - **Multi-idioma**: Español (`es-ES`) e Inglés (`en-US`).
- **Programación en Crestron Home (`Actions & Events`)**:
  - **Acciones**: `Start/Shutdown/Reboot/Force Stop VM (QEMU)` y `Container (LXC)` por `VMID`, más `Refresh Node Status`.
  - **Eventos**: `Proxmox Node Online`, `Proxmox Node Offline`, `High CPU Usage Alert`, `High Memory Usage Alert`.

## Crear un API Token en Proxmox VE (Recomendado)

1. En la web de Proxmox VE: **Datacenter → Permissions → Users → Add** (ej. `crestron@pve`).
2. En **Datacenter → Permissions → API Tokens → Add**:
   - **User**: `crestron@pve`
   - **Token ID**: `home` *(desmarca "Privilege Separation" o asigna permisos específicos abajo)*.
   - Copia el **Token ID** (`crestron@pve!home`) y el **Secret** (UUID).
3. En **Datacenter → Permissions → Add → API Token Permission**:
   - **Path**: `/`
   - **Role**: crea un rol con `Sys.Audit`, `VM.Audit`, `VM.PowerMgmt` *(y `Sys.PowerMgmt` solo si quieres permitir Reboot/Shutdown del nodo)*.

## Compilar y generar el `.pkg`

```bash
dotnet build src/Extension_Proxmox_VE_IP/Extension_Proxmox_VE_IP.csproj -c Release
```

## Ejecutar pruebas

```bash
dotnet test CrestronProxmox.sln
```

## Instalación en Crestron Home (Configure Pro)

1. Sube `Extension_Proxmox_VE_IP.pkg` al procesador en `\User\ThirdPartyDrivers\Import`.
2. En **Configure Pro** → **Pair Devices** → **Drivers** → **`Utility`** → **`Proxmox`** → **`Proxmox VE Node`**:
   - Ingresa la **IP** del servidor Proxmox (puerto `8006`).
   - Configura **`ApiTokenId`** (`crestron@pve!home`) y **`ApiTokenSecret`**.
   - *(Opcional)* Deja `NodeName` vacío para auto-detección, y ajusta `PollIntervalSeconds` o los umbrales de alerta de CPU/RAM.
