# Plan técnico — Overlay de animaciones sobre el escritorio de Windows

**Objetivo:** app que reproduce shaders, PNG estáticos, GIF, APNG, WebP animado, sprite sheets, vídeo (MP4/WebM con y sin alfa) y contenido web **encima del escritorio**, con el mínimo consumo de GPU y RAM posible. Referencia funcional: AnimaEngine (GIF/APNG/WEBP/sprite/MP4 + shaders sobre el escritorio).

## 1. Principios que determinan todo el diseño

1. **Un solo dispositivo GPU y un solo proceso de render** para todas las capas. N dispositivos = N contextos = VRAM y CPU multiplicados.
2. **Lo que no cambia no se dibuja.** El coste por frame debe ser proporcional a las capas que *cambiaron*, no al número de capas.
3. **Todo se decodifica una vez y vive en VRAM comprimido** (BC7/BC3), nunca en RAM como RGBA de 32 bits.
4. **Cero copias CPU↔GPU en vídeo.** Decodificación por hardware (Media Foundation + D3D11VA) y la textura va directa al shader.
5. **Cero motores pesados en el proceso base.** Nada de Electron/Qt/Python para el render (OpenAnima arranca con ~150-250 MB por Qt+Python). UI del editor en proceso aparte, que se cierra y libera.
6. **El escritorio manda:** overlay *click-through* por defecto, sin robar foco, sin VSync forzado, pausa total cuando no hay nada animado o la pantalla está bloqueada.

Presupuestos medibles (criterio de aceptación del proyecto):

| Estado | RAM (proceso render) | GPU |
|---|---|---|
| Sin capas / todo estático | < 40 MB | 0 % (0 presents/s) |
| 10 capas (PNG + 3 GIF 12 fps) | 90-140 MB | < 2 % en iGPU |
| + 1 vídeo 1080p60 con alfa | +25-40 MB | 6-10 % (decode HW) |
| + capa web activa (opcional) | +90-150 MB | +2 % |

Si una capa web está desactivada, su WebView2 **no existe** (no basta con ocultarla).

## 2. Stack recomendado

**Núcleo: C++20 + Win32 + Direct3D 11 + DirectComposition + Direct2D (solo UI ligera) + DirectXTex + Media Foundation + DXC.**

Por qué D3D11 y no D3D12: con pocas capas y draws triviales (quads), D3D11 tiene menos overhead de CPU y de VRAM (gestión de recursos automática), interopera de forma nativa con Media Foundation (`IMFDXGIDeviceManager`) y con DirectComposition. D3D12 solo compensa con cientos de objetos o escenas 3D complejas. Mantén la capa de GFX aislada para poder migrar a D3D12 sin tocar la lógica de escena.

Alternativa válida si el equipo prefiere Rust: `windows` crate + D3D11/DComp crudos + `naga`/DXC para shaders. **No** uses `wgpu` como base principal: no expone `CreateSwapChainForComposition` (transparencia por píxel real en DComp) y acabarías con hacks o con ventanas por capa.

Descartado: Electron (150-250 MB base), Qt/QML (60-120 MB + QMovie decodifica en CPU), Python (GIL + frames RGBA en RAM), WPF con capas grandes (composición en software en varios casos).

## 3. Arquitectura de composición (la decisión más importante)

```
┌─ Proceso "engine" (siempre vivo, sin UI) ──────────────────┐
│  scene graph (capas) → scheduler por capa → compositor    │
│  D3D11 device único ─┬─ swapchain de composición          │
│                      ├─ texture array por asset           │
│                      └─ PSO cache (disco)                 │
└───────────────────────────────────────────────────────────┘
        ▲ IPC mínimo (shared memory + named pipe)
┌─ Proceso "studio" (UI del editor, se cierra al salir) ────┐
└───────────────────────────────────────────────────────────┘
```

**Ventana overlay:**
- Una ventana **por monitor**, no una por capa. Estilo: `WS_POPUP | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_NOREDIRECTIONBITMAP`.
- Árbol DirectComposition: `IDCompositionDevice` + `IDCompositionTarget` (CreateTargetForHwnd, topmost=TRUE) + un `IDCompositionVisual` por capa. Root visual con `SetContent`/`SetOffset`/`SetTransform` (escala y rotación sin re-render).
- Contenido por capa:
  - **Estática / GIF / sprite / shader:** un único `IDCompositionSurface` (DXGI surface) del tamaño del *bounding box* de la capa, o una swapchain de composición si la capa se redibuja cada frame. Superficie pequeña = fill-rate y memoria proporcionales al asset, no a la pantalla.
  - **Vídeo:** swapchain de composición por capa (`CreateSwapChainForComposition` + `DXGI_ALPHA_MODE_PREMULTIPLIED`, 2-3 buffers, flip discard).
- **Transparencia real:** `CreateSwapChainForComposition` con alfa premultiplicado dentro de un visual DComp. Una swapchain creada con `CreateSwapChainForHwnd` es **siempre opaca** — es la trampa nº1 de este tipo de apps. Y con `WS_EX_NOREDIRECTIONBITMAP`, *todo* el contenido debe venir de visuales DComp (una ventana hija clásica no pintaría nada: por eso WebView2 va por `ICoreWebView2CompositionController`, no como hijo).
- **Click-through sin penalización:** la ventana es transparente a input (`WS_EX_TRANSPARENT`). Cuando una capa es interactiva, **no** quites el flag a la ventana completa (recompone toda la pantalla): pon esa capa en su **propia ventana pequeña** del tamaño del asset, sin `WS_EX_TRANSPARENT`, y quítale `WS_EX_NOACTIVATE` solo al pulsarla. Así el input y el hit-test se resuelven en un área de 200×200 px.
- **Sin borde de halo:** alfa premultiplicado en todo el pipeline (decodificación → shader → present). Mezclar straight-alpha con premultiplicado produce halos oscuros en GIFs con transparencia.

### 3.1 Reparto en dos servicios: aplicador (overlay) y estudio (UI + descargas)

La app se parte en **dos ejecutables independientes**. Esto es lo que permite que las animaciones sigan vivas y manipulables con la interfaz cerrada, y que la interfaz no quede residente en segundo plano:

| Servicio | Responsabilidad | Arranca | Termina |
|---|---|---|---|
| **Aplicador** (`animacard-engine.exe`) | Ventana overlay, composición DComp, reproducción, manipulación de capas (arrastrar, escala, opacidad, fps, click-through, orden), bandeja, hotkeys globales, persistencia de capas | Con la sesión de Windows (`HKCU\...\Run`, `--minimized`) | Solo desde la bandeja, cierre de sesión o *Salir* explícito |
| **Estudio** (`animacard-studio.exe`) | Interfaz (galería, tienda, ajustes), scraping del catálogo, metadatos, SteamCMD, indexado `library.json` | Bajo demanda: bandeja, hotkey o doble clic en una capa | Al cerrar su ventana: proceso terminado, **0 MB**, sin bandeja ni servicios ocultos |

**Contrato entre ambos (IPC):**

- Named pipe `\\.\pipe\animacard.v1` con mensajes **NDJSON** (una línea = un mensaje): `{v, requestId, type, payload}` → `{requestId, ok, error?, payload?}`. Versión en el nombre del pipe para no romper compatibilidad entre builds.
- **Estudio → Aplicador:** `listLayers`, `applyAsset`, `updateLayer` (x, y, scale, opacity, fps, clickThrough, visible, z, shaderParams), `removeLayer`, `setIdlePolicy`, `ping`.
- **Aplicador → Estudio:** `layerMoved`, `layerClosed`, `stateChanged`, `assetMissing` (eventos, sin respuesta).
- Miniaturas y bitmaps por **shared memory** (`CreateFileMapping`), nunca serializados por el pipe.
- **Un solo escritor por archivo:** el aplicador es dueño de la posición/escala/opacidad y las guarda en `layers.json`; el estudio es dueño del catálogo y de `library.json`. El otro lee por IPC, no escribiendo el mismo archivo.
- **Arranque y ciclo de vida:** si el aplicador no está, el estudio lo lanza y espera el pipe con backoff; mutex con nombre por servicio (instancia única) y el segundo proceso hace `ShowWindow` del primero. Si el estudio se cierra, el aplicador sigue y las capas se pueden manipular sin UI: arrastrar con clic izquierdo, rueda = escala, `Ctrl`+rueda = opacidad, menú contextual por capa y hotkeys.
- **Descargas:** pertenecen al estudio. Al cerrar con descargas activas se pregunta *cancelar* o *esperar*; por defecto cancela y mata el `steamcmd` registrado. Nunca queda `steamcmd.exe` huérfano ni un servicio residente.
- **Recuperación:** si el estudio crashea, el aplicador sigue con lo que tenía; al reabrir, el estudio reconcilia `library.json` con lo que haya en `steamapps/workshop/content/3474900/`.
- **Seguridad:** ACL del pipe limitada al SID del usuario actual, validación de longitudes/rutas y comandos enumerados (los IDs de Workshop viajan como argumentos separados, nunca como cadena de shell).

*Objetivos:* aplicar un asset < 100 ms, abrir el estudio < 400 ms en frío, y liberar > 95 % de su RAM en < 300 ms al cerrarlo.

## 4. Pipeline por formato: qué decodifica, dónde vive y cuánto cuesta

Regla general: **decodificar en carga, comprimir en VRAM, animar con UVs u offsets**. Un GIF de 512×512 y 60 frames ocupa 60 MB como RGBA8 y ~15 MB como BC7; si dura mucho, no es un sprite, es vídeo.

| Formato | Decodificador | Almacenamiento | Coste por frame en reproducción |
|---|---|---|---|
| **PNG/JPG/WebP estático** | WIC (`IWICBitmapDecoder`) o `stb_image` | 1 textura BC7 (o RGBA8 si necesita alfa suave y pocos MB) hasta 1024²; mipmaps solo si se escala < 50 % | 1 draw si se redibuja; **0 si no cambia** (la superficie DComp ya está compuesta) |
| **Sprite sheet / tira** | WIC | 1 textura, sin duplicar frames | 1 draw, UV desplazado por uniform |
| **GIF** | WIC (gif) o `giflib`; recomponer disposal en carga | Texture array BC7 (`Texture2DArray`, una slice por frame) | 1 draw, índice de slice por uniform |
| **APNG** | WIC no lo soporta: `libapng`/`wuffs`/`fpng` | Igual que GIF | Igual que GIF |
| **WebP animado** | `libwebp` (demux + decode) | Igual que GIF, o vídeo si > ~150 frames | Igual que GIF |
| **MP4/WebM/MOV** | **Media Foundation con `MF_SOURCE_READER_D3D_MANAGER`** (decode HW), salida NV12/P010 en textura | Textura compartida del decoder (2-4 del pool), **sin copia a CPU** | YUV→RGB en shader, 1 draw + present de su swapchain |
| **Vídeo con alfa** | WebM VP9 alfa / HEVC alfa por MF; si no hay soporte, `ffmpeg` como fallback | Igual + plano de alfa | 1 shader extra o 1 sample adicional |
| **Shaders** | HLSL → DXIL **en build time** (DXC), PSO cache en disco | 1 render target del tamaño de la capa (o mitad si es blur/glow) | Draws del efecto; apagado si la capa es invisible o el usuario está inactivo |
| **Contenido web** | WebView2 con `ICoreWebView2CompositionController` + DComp surface | Superficie compuesta por el navegador | Solo bajo demanda; `TrySuspend` al ocultar |

### 4.1 GIF/APNG: el mayor ahorro de RAM

1. Decodifica y **aplanado** (aplicando disposal 0/1/2/3 y transparencia) *una sola vez* al importar.
2. Empaqueta todos los frames en un `Texture2DArray` BC7 (8 bpp) o BC3 si el alfa es duro.
3. Guarda un *sidecar* cacheado en disco (`asset.gfcache`: dimensiones, fps por frame, delays, slices) para que el segundo arranque no vuelva a decodificar.
4. Si frames × área supera tu presupuesto (p. ej. > 64 MB), **transcodifica a WebM VP9 con alfa** en la importación (1-3 MB) y trátalo como vídeo. GIF y APNG de larga duración son un formato de imagen usado como vídeo: cuestan 20-40× más.
5. GIFs con delays irregulares: reproduce con timeline por frame, no con "60 fps / N".

### 4.2 Vídeo: cero copias

- `MFCreateDXGIDeviceManager` + `MFCreateVideoSampleAllocatorEx` con el **mismo** `ID3D11Device` del compositor; `IMFMediaEngine`/`SourceReader` configurado con `MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING`.
- El decoder escribe NV12 en textura del pool; el shader hace la matriz YUV→RGB (BT.709 limit range) y aplica alfa si existe. Nunca `MFVideoFormat_RGB32` (implica conversión y copia en CPU).
- Loop: seek a 0 con `SetCurrentPosition` (evita recargar el archivo) o mantener 2 decoders alternos si el seek provoca hitch.
- 4K: decodifica a resolución nativa solo si la capa se muestra ≥ 1:1; si no, usa `MF_MT_FRAME_SIZE` reducido o escala en shader.

### 4.3 Shaders

- Compila en build (DXC a DXIL) y guarda **PSO cache** en disco (`ID3D11Module`/`D3D11 pipeline cache` o tu propio blob). Compilar HLSL en runtime cuesta 50-500 ms de CPU y picos de RAM.
- Efectos caros (blur, glow, distorsión) a **½ resolución** de la capa + upsample; es la optimización con mejor relación calidad/coste.
- Un solo pass cuando sea posible; evita render targets intermedios de tamaño pantalla.
- Shader de composición único para todas las capas con `switch` por uniform, o PSOs separados: menos cambios de estado por frame.
- `#pragma pack_matrix` / constant buffers alineados a 256 B, actualizados con `Map(DISCARD)` una vez por frame y capa.

### 4.4 Web (la parte que hay que domesticar)

WebView2 pesa 90-150 MB por instancia en el mejor caso, y la transparencia con DComp tiene limitaciones (no se puede poner contenido del compositor detrás de contenido externo). Por eso:

- **Una sola** instancia de WebView2 en toda la app, reutilizada, en el proceso de render o en un proceso `web` que se mata al cerrar la capa.
- Activación bajo demanda: si no hay capa web, no se inicializa el runtime (0 MB).
- Límites: `CoreWebView2Settings` sin autoplay de vídeo, `SetVirtualHostNameToFolderMapping` para assets locales (sin servidor), `TrySuspend(true)` al ocultar, `MemoryUsageTargetLevel::Low`.
- Si el contenido solo necesita CSS/JS simples, es **más barato** tener un mini-motor de vectores propio (D2D + expresiones) que importar un navegador. Reserva WebView2 para HTML real.
- Alternativa de coste casi nulo: renderizar HTML a textura *offline* una vez (Chromium headless en la importación) y reproducirla como imagen/vídeo.

## 5. Scheduling: el 80 % del consumo real

El consumo no lo marca el número de capas, sino **cuántas veces presentas**.

- **Reloj maestro por capa**: cada capa tiene su fps (12 fps GIF, 24 fps vídeo, 60 fps shader) y su "próximo instante". El compositor despierta en el mínimo común y solo si hay algo que dibujar.
- **Un present por ventana por tick**, no por capa. Si no hay cambios: no despiertes, no presentes.
- Temporizador: `CreateWaitableTimerEx` con `CREATE_WAITABLE_TIMER_HIGH_RESOLUTION` + `SetThreadpoolTimer`; **nunca** `Sleep(1)` en bucle ni `PeekMessage` en spin.
- Swapchain: `DXGI_SWAP_EFFECT_FLIP_DISCARD`, `BufferCount=2`, `SetMaximumFrameLatency(1)`, `DXGI_PRESENT_DO_NOT_WAIT` para no bloquear si el compositor va saturado.
- **VSync solo mientras hay animación**: con overlays, sincronizar contra `DwmFlush` cuando el contenido es 60 fps; si todo es 12-24 fps, presenta a esa cadencia.
- **Estados de reposo (obligatorios)**: pantalla apagada/bloqueada (`WTSRegisterSessionNotification` + `MONITOR_OFF`), app en pantalla completa exclusiva (juego), ahorro de energía, usuario inactivo > N s → `SetContent(nullptr)` o `SetVisible(false)` en los visuales → 0 % GPU real, no reducido.
- Un hilo de render + un hilo de IO/decodificación + cola de uploads con presupuesto (p. ej. 8 MB/tick). Nada de un hilo por capa.

## 6. Memoria: presupuesto y desalojo

- **Presupuesto de VRAM configurable** (por defecto 25 % de la VRAM o 512 MB). Caché LRU de texturas por asset: al pasarse, libera la capa no visible más antigua y la recarga al mostrarse.
- Formato por defecto **BC7 sRGB premultiplicado**; `R8` para máscaras; `RGBA8` solo en capas pequeñas que necesitan alfa de alta calidad.
- Sin mipmaps salvo escala < 50 %; sin MSAA; sin HDR; sin `D3D11_CREATE_DEVICE_DEBUG` en release; sin contadores de GPU en release.
- Uploads con `UpdateSubresource` una vez por asset, no por frame. Reutiliza staging buffers.
- El *engine* no guarda bitmaps en RAM después del upload: libera el buffer de CPU inmediatamente (excepto si se va a exportar).
- Los decodificadores de vídeo se destruyen al ocultar la capa (30-60 MB cada uno).
- IPC con `FILE_MAP_READ` compartido para miniaturas del editor; nunca serializar bitmaps por pipe.

## 7. Plan por fases (con criterio de aceptación medible)

**F0 — Spike de overlay transparente (3-5 días).** Ventana `WS_EX_NOREDIRECTIONBITMAP` + DComp + swapchain de composición premultiplicada con un quad animado; click-through; multi-monitor; sin UI.
*Aceptación:* PNG con alfa encima del escritorio y de una ventana a pantalla completa, sin halo, 0 % GPU cuando el quad está quieto, 60 fps estables cuando se mueve, < 35 MB RAM.

**F1 — Assets estáticos + sprites (1 semana).** WIC → BC7 (DirectXTex, encode en GPU), atlas de sprites, transformaciones por DComp (`SetTransform2D`), caché en disco, LRU de VRAM.
*Aceptación:* 30 PNG de 512² cargan en < 400 ms, 12 MB de VRAM, 0 draws/s en reposo.

**F2 — GIF / APNG / WebP animado (1-1.5 semanas).** Decodificación con aplanado, `Texture2DArray`, sidecar `.gfcache`, transcodificación a WebM al pasar del presupuesto, scheduler por capa con delays reales.
*Aceptación:* 10 GIF 12 fps simultáneos < 2 % GPU en iGPU, < 140 MB RAM, CPU < 3 % de un núcleo.

**F3 — Vídeo con hardware decode (1.5 semanas).** Media Foundation + D3D11VA, YUV→RGB en shader, loop sin hitch, pausa/seek, vídeo con alfa (VP9/HEVC) y fallback `ffmpeg` para formatos raros.
*Aceptación:* 1080p60 con alfa < 10 % GPU y < 40 MB extra de RAM; sin copias de frame en CPU (verificado en GPUView).

**F4 — Shaders (1 semana).** Pipeline HLSL/DXIL, PSO cache en disco, passes a ½ resolución, parámetros por capa (uniforms), composición con el resto de capas.
*Aceptación:* cambio de shader en caliente < 150 ms; efecto blur activo sobre 800×600 < 3 % GPU; sin recompilaciones al arrancar.

**F5 — Editor / UI (2 semanas).** Proceso aparte (WinUI 3, WPF o D2D propio), biblioteca de assets con miniaturas por shared memory, inspector de capa, drag & drop de archivos, bandeja del sistema y atajos globales.
*Aceptación:* cerrar el editor devuelve la RAM al estado base (< 40 MB); abrir el editor no afecta al fps de las capas.

**F6 — Capa web opcional (1-1.5 semanas).** WebView2 con `ICoreWebView2CompositionController` en un visual DComp, una sola instancia, suspensión al ocultar, sin servidor local.
*Aceptación:* sin capas web, 0 MB del runtime; capa web oculta, < 3 MB/s de CPU y 0 % GPU.

**F7 — Pasada de rendimiento y entrega (1 semana).** ETW/GPUView/PIX, presupuestos automatizados en CI, perfil de consumo con batería, instalador MSIX, autoarranque opcional.

Total realista para una persona con experiencia en Win32/D3D: **8-10 semanas** hasta v1.0 con todo; **3-4 semanas** hasta un producto usable con PNG + GIF + APNG + sprites + vídeo (sin web ni shaders avanzados).

## 8. Estructura de repositorio propuesta

```
src/
  app/        bandeja, atajos, ajustes, autostart, IPC
  overlay/    ventana Win32, DComp target/visuals, hit-test, multi-monitor/DPI
  gfx/        device D3D11, swapchains, PSO cache, shaders HLSL/DXIL, uploads
  media/      decoders: wic, gif, apng, webp, mf_video, webview2
  scene/      capas, timeline, scheduler, dirty tracking, estados de reposo
  assets/     caché LRU de VRAM, atlas, presupuesto, sidecars .gfcache
  studio/     UI del editor (proceso aparte)
shaders/      .hlsl + compilados .dxil
third_party/  DirectXTex, libwebp, wuffs/libapng, giflib, ffmpeg (solo decode)
```

Regla de dependencias: `scene` no incluye headers de D3D; `media` no conoce ventanas; `overlay` no conoce formatos. Así se puede testear el scheduler sin GPU.

## 9. Trampas conocidas (cada una cuesta días si se descubre tarde)

1. **Swapchain por HWND = opaca.** Hay que usar `CreateSwapChainForComposition` + visual DComp para alfa por píxel.
2. **`WS_EX_LAYERED` + D3D**: usar layered con contenido D3D fuerza copia y limita; solo si necesitas `UpdateLayeredWindow` con GDI.
3. **`WS_EX_NOREDIRECTIONBITMAP`**: cualquier cosa que pinte en la superficie de la ventana (incluida una WebView2 hija clásica) desaparece. Usa composition controller.
4. **Alfa premultiplicado** en todo el pipeline; si no, halos en GIF y bordes sucios en vídeo con alfa.
5. **GIF mal aplanado** (disposal/transparencia): frames con "fantasmas"; se arregla en la importación, no en el render.
6. **Recompilar shaders al cargar**: 100-500 ms de hitch y picos de RAM.
7. **Una ventana por capa**: cada una es una superficie compuesta por DWM; 20 capas = 20 presents y overhead de compositor. Una ventana por monitor + visuales.
8. **Presentar siempre a 60 fps** "porque es más simple": es el 90 % del consumo de estas apps.
9. **No pausar con pantalla bloqueada / juego en fullscreen exclusivo**: la app se come la GPU mientras juegas y el usuario la desinstala.
10. **WebView2 inicializado al arrancar**: +100 MB permanentes aunque nunca uses web.
11. **DPI**: ventana por monitor con `SetProcessDpiAwarenessContext(PER_MONITOR_AWARE_V2)` y coordenadas en píxeles físicos; escalar con `SetTransform` de DComp, no re-renderizando texturas.
12. **No excluirse de capturas** si el usuario graba: `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` como opción.

## 10. Cómo medir (sin esto, "optimizado" es una opinión)

- **GPU por proceso:** Administrador de tareas → pestaña Rendimiento, o `PresentMon --process_name engine.exe` (ms de CPU/GPU por frame, presents/s).
- **Presentaciones:** contador interno de presents/s; en reposo debe ser 0.
- **VRAM:** `IDXGIAdapter3::QueryVideoMemoryInfo` (local + non-local) en un overlay de debug (F12).
- **RAM:** VMMap / `GetProcessMemoryInfo` (Private Working Set) por proceso; vigilar el *commit* durante 1 h de reproducción (fugas de texturas).
- **Frames perdidos:** GPUView/ETW (`Microsoft-Windows-DxgKrnl`) para confirmar que el vídeo no copia a CPU.
- **Arranque:** `GetTickCount64` desde `WinMain` hasta el primer present.

Perfiles de aceptación en CI: (a) 10 GIF, (b) 30 PNG, (c) 1 vídeo 1080p60, (d) 1 shader blur — cada uno con umbrales de GPU y RAM; el build falla si se superan.

## 11. Si hay prisa: receta mínima con el 80 % del valor

1. F0 + F1 + F2 (PNG, sprites, GIF, APNG) = **2-3 semanas** y ya superas a la mayoría de apps del género en consumo.
2. Añade vídeo con MF (F3) porque es la razón por la que muchos usuarios instalan estas apps.
3. Deja shaders (F4) y web (F6) para v1.1: son los que más RAM y tiempo de desarrollo consumen por usuario.
4. El editor puede ser deliberadamente simple: lista de capas + inspector + arrastrar con el ratón.

## 12. Resumen de decisiones

| Decisión | Elección | Motivo |
|---|---|---|
| Lenguaje/render | C++20 + D3D11 + DComp | Control total de transparencia, memoria y presents |
| Ventanas | 1 por monitor (overlay) + 1 pequeña por capa interactiva | Menos superficies compuestas por DWM |
| GIF/APNG | Texture array BC7 + cache en disco, WebM si es grande | 4× menos VRAM, 0 decodificación por frame |
| Vídeo | Media Foundation + D3D11VA, NV12 en shader | Sin copias CPU, decode por hardware |
| Escena | Scheduler por capa, present solo si hay cambio | Consumo proporcional a lo que se mueve |
| UI | Proceso aparte, sin Electron/Qt/Python | RAM base mínima cuando no editas |
| Web | WebView2 bajo demanda, 1 instancia | Es lo único que no se puede hacer barato |
| Procesos | 2 servicios: aplicador (siempre) + estudio (bajo demanda, cerrable) | Animaciones vivas con la UI cerrada y 0 MB de UI en segundo plano |

## 13. Requisito añadido: Tienda de la Steam Workshop

Requisito nuevo (solo tienda): la app incluye una pantalla que muestra el catálogo de la Workshop de AnimaEngine (`appid 3474900`) con miniaturas, títulos y metadatos, y descarga la animación elegida al disco. **Sin API key, sin cuenta de Steam y sin permisos de administrador.**

### 13.1 Catálogo (descubrimiento de IDs, sin API key)

1. **Listar:** `GET https://steamcommunity.com/workshop/browse/?appid=3474900&browsesort={ORDEN}&p={PAGINA}&section=readytouseitems[&searchtext={TEXTO}]`
   - `browsesort`: `trend` (tendencia), `mostrecent` (recientes), `popular` (más populares).
   - `p`: página, desde 1; ~30 ítems por página.
   - `searchtext`: filtro opcional por nombre.
   - `User-Agent` de navegador **obligatorio** (`Mozilla/5.0 (Windows NT 10.0; Win64; x64)`) para que Steam no bloquee la petición.
2. **Extraer los IDs** del HTML con una regex tolerante sobre `sharedfiles/filedetails/?id=(\d+)`, deduplicando con `Set`.
3. **Metadatos en lote:** `POST https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/` con `Content-Type: application/x-www-form-urlencoded`, `itemcount=N` y `publishedfileids[0..N-1]` (lotes de 50; 100 es el máximo práctico).
4. Campos a guardar: `publishedfileid`, `title`, `description`, `preview_url`, `file_size`, `time_created`, `time_updated`, `views`, `subscriptions`, `tags[].tag`, `banned`, `visibility`.
5. `file_url` llega **vacío** a propósito: no existe descarga HTTP del archivo; solo `hcontent_file`, que resuelve SteamCMD.

Cliente: caché de páginas 10 min y de metadatos 24 h, máximo 1 req/s, `User-Agent` identificable, reintento con backoff, y búsqueda sobre el catálogo ya cacheado (cero peticiones por pulsación de tecla). Si el HTML de Steam cambia, *fallback*: `IPublishedFileService/QueryFiles` con una API key opcional que el usuario pegue en Ajustes, o IDs pegados a mano.

### 13.2 Descarga (SteamCMD)

```
steamcmd.exe +force_install_dir <root> +login anonymous \
  +workshop_download_item 3474900 <id> +quit
```

- **Verificado en pruebas:** `+workshop_download_item 3474900 3818527755` → `Success. Downloaded item ... (95078694 bytes)`. AnimaEngine (3474900) permite descarga anónima.
- **Límite confirmado:** Wallpaper Engine (`431960`, p. ej. `820630650`) responde `ERROR! Download item ... failed (No match)` porque Valve exige licencia del app; no es un bug del cliente ni se arregla con reintentos. La tienda se limita a `3474900`; si se habilita otro `appid`, la UI debe pedir una cuenta con licencia (`+login <usuario>`, nunca guardar la contraseña) y explicar el motivo del fallo.
- **Rutas:** destino real `<root>/steamapps/workshop/content/3474900/<id>/`. En desarrollo `steamcmd.exe` va en `resources/bin/`; en producción se descarga al primer uso en `%LOCALAPPDATA%\<App>\steamcmd\` (ZIP oficial) para no empaquetar ~20 MB ni requerir admin. Datos de la app en `%APPDATA%\<App>\`.
- **Cola serial:** una sola instancia de `steamcmd` a la vez (bloquea su directorio). Estados `pending → running → success | failed | canceled`, timeout de inactividad 120 s, 2 reintentos y cancelación matando el PID registrado.
- **Progreso:** leer stdout en streaming y extraer el porcentaje con `\[\s*(\d{1,3})%\s*\]`; si el ítem no imprime porcentaje, mostrar estado indeterminado con bytes creciendo en disco. La descarga corre en un hilo/proceso secundario: la UI nunca se congela.
- **Proceso:** `CreateProcess`/`spawn` con lista de argumentos (`shell: false`), `id` validado con `^\d{1,20}$`, rutas normalizadas y comprobadas contra el directorio permitido.
- **Post-descarga:** verificar existencia y tamaño > 0, detectar el formato **por cabecera**, ignorar `workshop.vdf` y la portada estática, y quedarse con `.apng`, `.gif`, `.webm` o `.mp4`. Registrar en la biblioteca local (`gifs.json`), generar miniatura desde `preview_url` (cacheada en disco: `%APPDATA%\<App>\preview-cache\<id>.jpg`) y refrescar la galería. Mostrar `file_size` antes de descargar y permitir desinstalar borrando la carpeta del ítem.

### 13.3 Criterios de aceptación

| Caso | Objetivo |
|---|---|
| Catálogo, primera página | < 3 s en frío, < 1,5 s con caché |
| 100 ítems con metadatos | < 2 s, sin bloquear la UI |
| Scroll infinito | 60 fps de scroll mientras carga |
| Descarga de 95 MB | Progreso en < 1 s, cancelable, 0 `steamcmd.exe` huérfanos |
| Sin API key / cuenta / admin | La tienda funciona completa desde el primer arranque |
| Fallo de appid con licencia | Mensaje claro y accionable, sin reintentos infinitos |

## 14. Presupuesto de consumo por servicio

Cifras **objetivo de diseño** (presupuesto), no mediciones: sirven para decidir arquitectura y para fijar los umbrales de CI de §10. Cada una debe validarse con `PresentMon`, Administrador de tareas y VMMap en la build real.

| Servicio / estado | RAM | GPU | Notas |
|---|---|---|---|
| **Aplicador** en reposo (sin capas, o todo estático/pausado) | 25-40 MB | 0 % (0 presents/s) | Sin swapchain activa, visuales ocultos |
| **Aplicador** con 3 animaciones (GIF/APNG) | 60-90 MB | ~1 % iGPU | 1 superficie DComp por capa |
| **Aplicador** con 10 capas (PNG + 3 GIF 12 fps) | 90-140 MB | < 2 % iGPU | CPU < 3 % de un núcleo |
| **Aplicador** + 1 vídeo 1080p60 con alfa | +25-40 MB | 6-10 % | Decodificación por hardware (D3D11VA) |
| **Estudio cerrado** | **0 MB** | 0 % | Proceso terminado, sin bandeja ni servicios |
| **Estudio abierto** (galería/tienda) | 40-90 MB | 0-2 % | UI nativa, sin Chromium |
| **Durante descarga** | +30-60 MB | ~0 % | `steamcmd.exe`, proceso externo que muere al acabar |
| **VRAM** | — | — | 10 GIF 512² en BC7 ≈ 15 MB; presupuesto por defecto 512 MB |

**Totales realistas del plan:**

- ~35 MB con la app en segundo plano sin animaciones.
- ~150-200 MB con 3-4 animaciones y el estudio abierto.
- ~250 MB en el peor caso (10 capas + vídeo + UI).

**Por qué el original consume más:** el requisito publicado de AnimaEngine (1024 MB de RAM mínimo) es coherente con cachear frames APNG en RAM como RGBA de 32 bits: un APNG de 1080×1920 y 120 frames son ~995 MB solo en frames decodificados. El plan evita ese pico con tres decisiones: frames en `Texture2DArray` BC7 (4× menos), un único dispositivo GPU y presentar solo cuando algo cambia. Si el estudio está cerrado, su consumo es cero porque el proceso no existe.
