# 📸 B&P — Backup SmartPhone & Ordena tus Fotos en PC

Asistente sencillo, moderno y pensado para **cualquier persona (incluidas personas mayores)** que permite hacer copias de seguridad de un móvil Android en el ordenador y organizar carpetas antiguas de fotos en el PC sin complicaciones.

> **by [WoRFReD](https://github.com/WoRFReD)** · Canal: **[FlashChip](https://youtube.com/@flashchiped)** · [Telegram @MAIKI1905](https://t.me/MAIKI1905) · [flashchip.es](https://flashchip.es)

---

## ✨ Funciones principales

### ✨ Rescate Completo (Todo en Uno) + Pausar y seguir mañana
* **Un solo asistente guiado para todo:** une en una única carpeta maestra —y sin duplicados entre fuentes— las fotos del **Móvil Android + Google Fotos (15 GB) + PC y Discos Duros Externos**.
* **Guardar y continuar otro día:** si cierras la app o pulsas `⏸️ Seguir mañana`, guarda exactamente por dónde ibas. Al volver a abrirla, limpia archivos temporales `.byp_tmp`, **verifica automáticamente que la última foto guardada quedó intacta** y retoma sin duplicar nada gracias al índice persistente de hashes (SHA-256 + dHash).

### 📱 Modo 1: Copiar desde móvil Android
* **Detección inteligente por USB / MTP:** detecta automáticamente si el móvil está en modo *Solo carga* (con guía visual paso a paso adaptada a marcas como Samsung, Xiaomi, Motorola, Google, etc.) o con la pantalla bloqueada.
* **Escaneo por categorías claras + miniaturas reales:** Cámara, WhatsApp, Telegram, Capturas de pantalla, Descargas y **Documentos importantes** (PDF, Word, Excel, PowerPoint...).
* **Nombre de carpeta automático:** lee el nombre real del móvil y permite editarlo con un clic (`✏️ Editar nombre`).
* **Copia segura y verificación:** nunca corta ni borra a ciegas; solo permite liberar espacio en el móvil de los archivos ya verificados en el PC.

### 🗂️ Modo 2: Organizar fotos ya guardadas en el PC
* **Selector multi-carpeta (`➕ Añadir carpeta`):** junta copias antiguas de varios móviles o tarjetas SD en una sola estructura ordenada sin modificar ni borrar las carpetas originales.
* **Estructura limpia:** `Año \ Categoría \ Mes \ Videos` (por ejemplo `2026\01_Camara\11 - Noviembre\Videos`).
* **Corrección automática de fechas de Windows:** lee la fecha real EXIF de captura (o fecha del nombre del archivo) y corrige las fechas de creación y modificación en Windows.

### ☁️ Modo 3: Rescatar Google Fotos (Nube 15 GB llena)
* **Acceso directo a Google Takeout (solo Google Fotos):** guía visual en 3 pasos para descargar tu biblioteca sin perder calidad.
* **Lectura directa de `.zip` y `.json`:** lee los archivos `.zip` de Google Takeout sin descomprimirlos a mano, empareja cada foto/vídeo con su `.json` (`.json` y `.supplemental-metadata.json`), restaura la **fecha real** y elimina duplicados entre álbumes y carpetas anuales.
* **Guía segura para liberar los 15 GB:** paso a paso al terminar para desactivar la copia en el móvil, vaciar Google Fotos y su Papelera, y revisar Google One (WhatsApp en Drive / Gmail).

### 🧹 Limpieza inteligente y Accesibilidad
* **Eliminación de duplicados exactos (SHA-256) y visuales (dHash):** si una foto está en Cámara y en WhatsApp, conserva automáticamente la de mayor calidad.
* **Filtro instantáneo de GIFs y stickers** de WhatsApp.
* **Detector offline de memes y «Buenos días»** (con OCR nativo de Windows): los aparta sin borrar nada en `Fotos para eliminar (revisar antes)`.
* **Guía por voz en español** (`🔊 Leer en voz alta`).
* **Actualizaciones automáticas OTA** directamente desde GitHub Releases.

---

## ⬇️ Descarga

Descarga la última versión de **`ByP_Fotos.exe`** en la sección de [Releases](https://github.com/WoRFReD/ByP_Fotos/releases/latest).

### 🧪 Modo prueba rápido
Puedes ejecutar el ejecutable con `--limit 4` para copiar solo los 4 archivos más recientes de cada categoría y probar sin esperar:
```powershell
ByP_Fotos.exe --limit 4
```
