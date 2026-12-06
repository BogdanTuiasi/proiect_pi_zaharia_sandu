using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Sockets;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Meta.XR;
using UnityEngine;
using UnityEngine.Serialization;

//Format pachete trimise intre Unity si server:
//
//      [packet_length: 4 bytes, big-endian]
//      [metadata_length: 4 bytes, big-endian]
//      [metadata: JSON codificat UTF-8]
//      [imagine: JPEG]
//
//      packet_length = 4 + metadata + imagine

public class PassthroughTcpSender : MonoBehaviour
{
    [Header("Camera")]
    [FormerlySerializedAs("cameraAccess")]
    [SerializeField] private PassthroughCameraAccess leftCameraAccess;
    [SerializeField] private PassthroughCameraAccess rightCameraAccess;

    [Header("Server")]
    //pentru conexiune wifi
    //[SerializeField] private string serverIp = "192.168.1.100";
    //pentru conexiune USB
    [SerializeField] private string serverIp = "127.0.0.1";
    [SerializeField] private int port = 5000;

    [Header("Streaming")]
    [SerializeField, Range(1, 60)] private int fps = 10;
    [SerializeField, Range(1, 100)] private int jpegQuality = 65;
    [SerializeField] private string targetLanguage = "ro";

    private const int MaxFrameBytes = 20_000_000;
    private const int MaxMetadataBytes = 65_536;
    private const int MaxPacketBytes = sizeof(uint) + MaxMetadataBytes + MaxFrameBytes * 2;
    // A single request acts as the processing slot/credit. Frames captured while
    // it is occupied remain local and are not queued for stale server processing.
    private const int MaxPendingFrames = 1;

    [Serializable]
    private class ConfigMetadata
    {
        public string type;
        public int fps;
        public int jpeg_quality;
        public string target_language;
    }

    [Serializable]
    private class FrameMetadata
    {
        public string type;
        public string frame_id;
        public string capture_timestamp;
        public string camera_id;
        public int left_width;
        public int left_height;
        public int right_width;
        public int right_height;
        public int left_length;
        public int right_length;
        public RegionMetadata[] left_regions;
        public RegionMetadata[] right_regions;
    }

    [Serializable]
    public sealed class RegionPoint
    {
        public int x;
        public int y;
    }

    [Serializable]
    public sealed class RegionMetadata
    {
        public string region_id;
        public string source_text;
        public string translation;
        public bool translation_pending;
        public float score;
        public RegionPoint[] polygon;
    }

    private class PendingFrame
    {
        public string CaptureTimestamp;
        public string CameraId;
        public int LeftWidth;
        public int LeftHeight;
        public int RightWidth;
        public int RightHeight;
        public Pose CameraPose;
    }

    public sealed class MatchedFrame
    {
        public ulong FrameId { get; }
        public string CaptureTimestamp { get; }
        public string CameraId { get; }
        public int LeftWidth { get; }
        public int LeftHeight { get; }
        public int RightWidth { get; }
        public int RightHeight { get; }
        public Pose CameraPose { get; }
        public RegionMetadata[] LeftRegions { get; }
        public RegionMetadata[] RightRegions { get; }

        public MatchedFrame(
            ulong frameId,
            string captureTimestamp,
            string cameraId,
            int leftWidth,
            int leftHeight,
            int rightWidth,
            int rightHeight,
            Pose cameraPose,
            RegionMetadata[] leftRegions,
            RegionMetadata[] rightRegions)
        {
            FrameId = frameId;
            CaptureTimestamp = captureTimestamp;
            CameraId = cameraId;
            LeftWidth = leftWidth;
            LeftHeight = leftHeight;
            RightWidth = rightWidth;
            RightHeight = rightHeight;
            CameraPose = cameraPose;
            LeftRegions = leftRegions;
            RightRegions = rightRegions;
        }
    }

    public MatchedFrame ReceivedFrame { get; private set; }
    public ulong ReceivedFrameId => ReceivedFrame?.FrameId ?? 0;
    public int SentFrameCount => sentFrames;
    public event Action<MatchedFrame> FrameReceived;
    public event Action<string> TargetLanguageChanged;

    private TcpClient client;
    private NetworkStream stream;
    private Texture2D leftImage;
    private Texture2D rightImage;
    private readonly Dictionary<ulong, PendingFrame> pendingFrames = new();

    private bool sending;
    private bool destroyed;
    private bool cameraReadyLogged;
    private bool pendingLimitLogged;

    private float nextFrame;
    private float nextWaitingLog;
    private float nextStatsLog;
    private int sentFrames;
    private ulong nextFrameId = 1;

    private async void Start()
    {
        Debug.Log($"[TCP] Sender pornit pe '{gameObject.name}'.");

        if (leftCameraAccess == null || rightCameraAccess == null)
        {
            Debug.LogError(
                "[TCP] Camerele Left/Right Camera Access nu sunt asignate in Inspector.");
            enabled = false;
            return;
        }

        try
        {
            client = new TcpClient { NoDelay = true };

            Debug.Log(
                $"[TCP] Incerc conectarea la {serverIp}:{port}...");

            await client.ConnectAsync(serverIp, port);

            if (destroyed)
                return;

            stream = client.GetStream();
            nextStatsLog = Time.unscaledTime + 5f;

            Debug.Log($"[TCP] Conectat la {serverIp}:{port}.");
            await ReadConfigAsync(stream);
            _ = ReceiveFramesAsync(stream);
        }
        catch (Exception e)
        {
            if (!destroyed)
            {
                Debug.LogError(
                    $"[TCP] Conectarea a esuat: {e}");
            }

            CloseConnection();
        }
    }

    private async Task ReadConfigAsync(NetworkStream input)
    {
        var packetLengthHeader = new byte[sizeof(uint)];
        var metadataLengthHeader = new byte[sizeof(uint)];

        await ReadExactAsync(input, packetLengthHeader);
        uint packetLength = ReadUInt32BigEndian(packetLengthHeader, 0);

        await ReadExactAsync(input, metadataLengthHeader);
        uint metadataLength = ReadUInt32BigEndian(metadataLengthHeader, 0);

        var metadataBytes = new byte[(int)metadataLength];
        await ReadExactAsync(input, metadataBytes);

        string json = new UTF8Encoding(false, true).GetString(metadataBytes);
        ConfigMetadata config = JsonUtility.FromJson<ConfigMetadata>(json);

        if (config == null || config.type != "config")
            throw new InvalidDataException("Pachetul initial nu este de tip config.");

        if (config.fps > 0)
            fps = Mathf.Clamp(config.fps, 1, 60);

        if (config.jpeg_quality > 0)
            jpegQuality = Mathf.Clamp(config.jpeg_quality, 1, 100);

        if (!string.IsNullOrEmpty(config.target_language))
        {
            targetLanguage = config.target_language;
            TargetLanguageChanged?.Invoke(targetLanguage);
        }

        Debug.Log($"[TCP] Config primit: FPS={fps}, Quality={jpegQuality}, Lang={targetLanguage}");
    }

    private async void Update()
    {
        if (stream == null || sending || leftCameraAccess == null || rightCameraAccess == null)
            return;

        if (!leftCameraAccess.IsPlaying || !rightCameraAccess.IsPlaying)
        {
            if (Time.unscaledTime >= nextWaitingLog)
            {
                Debug.Log(
                    "[TCP] Conexiune activa. Astept cadrele camerei...");
                nextWaitingLog = Time.unscaledTime + 5f;
            }

            return;
        }

        if (!cameraReadyLogged)
        {
            var resolution = leftCameraAccess.CurrentResolution;

            Debug.Log(
                $"[TCP] Camera este pregatita: " +
                $"{resolution.x}x{resolution.y}.");

            cameraReadyLogged = true;
        }

        if (!leftCameraAccess.IsUpdatedThisFrame ||
            Time.unscaledTime < nextFrame)
            return;

        if (pendingFrames.Count >= MaxPendingFrames)
        {
            if (!pendingLimitLogged)
            {
                Debug.LogWarning(
                    $"[TCP] Limita de {MaxPendingFrames} cadre pending a fost atinsa; omit cadre noi.");
                pendingLimitLogged = true;
            }

            return;
        }
        pendingLimitLogged = false;

        sending = true;
        nextFrame = Time.unscaledTime + 1f / Mathf.Max(1, fps);

        try
        {
            DateTime captureTimestamp = leftCameraAccess.Timestamp;
            Pose cameraPose = leftCameraAccess.GetCameraPose();
            string cameraId = leftCameraAccess.CameraPosition.ToString().ToLowerInvariant();

            byte[] leftJpg = EncodeEye(leftCameraAccess, ref leftImage, out var leftSize);
            byte[] rightJpg = EncodeEye(rightCameraAccess, ref rightImage, out var rightSize);

            ulong frameId = nextFrameId++;

            var metadata = new FrameMetadata
            {
                type = "frame",
                frame_id = frameId.ToString(CultureInfo.InvariantCulture),
                capture_timestamp = captureTimestamp.ToString("O", CultureInfo.InvariantCulture),
                camera_id = cameraId,
                left_width = leftSize.x,
                left_height = leftSize.y,
                right_width = rightSize.x,
                right_height = rightSize.y,
                left_length = leftJpg.Length,
                right_length = rightJpg.Length
            };
            byte[] metadataBytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(metadata));

            if (metadataBytes.Length == 0 || metadataBytes.Length > MaxMetadataBytes)
                throw new InvalidDataException($"Dimensiune metadata invalida: {metadataBytes.Length}");

            // Packet: [packet length][metadata length][UTF-8 JSON][JPEG left][JPEG right], lengths are big-endian.
            int packetLength = sizeof(uint) + metadataBytes.Length + leftJpg.Length + rightJpg.Length;
            byte[] header = new byte[sizeof(uint) * 2];
            WriteUInt32BigEndian(header, 0, (uint)packetLength);
            WriteUInt32BigEndian(header, sizeof(uint), (uint)metadataBytes.Length);

            // Register before the first write so a fast response can be matched immediately.
            pendingFrames.Add(frameId, new PendingFrame
            {
                CaptureTimestamp = metadata.capture_timestamp,
                CameraId = cameraId,
                LeftWidth = leftSize.x,
                LeftHeight = leftSize.y,
                RightWidth = rightSize.x,
                RightHeight = rightSize.y,
                CameraPose = cameraPose
            });

            NetworkStream output = stream;

            await output.WriteAsync(header, 0, header.Length);
            await output.WriteAsync(metadataBytes, 0, metadataBytes.Length);
            await output.WriteAsync(leftJpg, 0, leftJpg.Length);
            await output.WriteAsync(rightJpg, 0, rightJpg.Length);

            if (destroyed)
                return;

            sentFrames++;

            if (sentFrames == 1)
            {
                Debug.Log(
                    $"[TCP] Primul cadru trimis: ID {frameId}, {leftJpg.Length + rightJpg.Length} bytes.");
            }

            if (Time.unscaledTime >= nextStatsLog)
            {
                Debug.Log(
                    $"[TCP] Total cadre trimise: {sentFrames}. " +
                    $"Ultimul JPEG: L={leftJpg.Length}, R={rightJpg.Length} bytes.");

                nextStatsLog = Time.unscaledTime + 5f;
            }
        }
        catch (Exception e)
        {
            if (!destroyed)
                Debug.LogError($"[TCP] Trimiterea a esuat: {e}");

            CloseConnection();
        }
        finally
        {
            sending = false;
        }
    }

    private byte[] EncodeEye(PassthroughCameraAccess camera, ref Texture2D eyeImage, out Vector2Int size)
    {
        size = camera.CurrentResolution;
        if (eyeImage == null ||
            eyeImage.width != size.x ||
            eyeImage.height != size.y)
        {
            if (eyeImage != null)
                Destroy(eyeImage);

            eyeImage = new Texture2D(
                size.x,
                size.y,
                TextureFormat.RGBA32,
                false);
        }

        // Memoria returnata de GetColors apartine API-ului.
        eyeImage.SetPixelData(camera.GetColors(), 0);
        eyeImage.Apply(false);

        byte[] jpg = eyeImage.EncodeToJPG(jpegQuality);
        if (jpg.Length == 0 || jpg.Length > MaxFrameBytes)
            throw new InvalidDataException($"Dimensiune JPEG invalida: {jpg.Length}");
        return jpg;
    }

    private static async Task ReadExactAsync(NetworkStream input, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int count = await input.ReadAsync(buffer, offset, buffer.Length - offset);
            if (count == 0)
                throw new EndOfStreamException("Serverul a inchis conexiunea.");
            offset += count;
        }
    }

    private async Task ReceiveFramesAsync(NetworkStream input)
    {
        bool firstFrame = true;
        var packetLengthHeader = new byte[sizeof(uint)];
        var metadataLengthHeader = new byte[sizeof(uint)];

        try
        {
            while (!destroyed)
            {
                await ReadExactAsync(input, packetLengthHeader);
                uint packetLength = ReadUInt32BigEndian(packetLengthHeader, 0);
                if (packetLength < sizeof(uint) + 1 || packetLength > MaxPacketBytes)
                    throw new InvalidDataException($"Lungime pachet invalida: {packetLength}");

                await ReadExactAsync(input, metadataLengthHeader);
                uint metadataLength = ReadUInt32BigEndian(metadataLengthHeader, 0);
                if (metadataLength == 0 || metadataLength > MaxMetadataBytes ||
                    metadataLength > packetLength - sizeof(uint))
                    throw new InvalidDataException($"Lungime metadata invalida: {metadataLength}");

                if (packetLength != sizeof(uint) + metadataLength)
                    throw new InvalidDataException("Rezultatul serverului trebuie sa contina doar metadata.");

                uint imageLength = packetLength - sizeof(uint) - metadataLength;
                if (imageLength != 0)
                    throw new InvalidDataException("Rezultatul serverului nu trebuie sa contina un JPEG.");

                var metadataBytes = new byte[(int)metadataLength];
                await ReadExactAsync(input, metadataBytes);
                string metadataJson = new UTF8Encoding(false, true).GetString(metadataBytes);
                FrameMetadata metadata = JsonUtility.FromJson<FrameMetadata>(metadataJson);
                if (metadata == null || metadata.type != "processing_result" ||
                    string.IsNullOrEmpty(metadata.capture_timestamp) ||
                    string.IsNullOrEmpty(metadata.camera_id) ||
                    metadata.left_width <= 0 || metadata.left_height <= 0 ||
                    metadata.right_width <= 0 || metadata.right_height <= 0 ||
                    !ulong.TryParse(metadata.frame_id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong frameId))
                    throw new InvalidDataException("Metadata rezultat invalida.");

                if (destroyed)
                    return;

                if (!pendingFrames.TryGetValue(frameId, out PendingFrame pendingFrame))
                {
                    throw new InvalidDataException($"Rezultat fara cadru pending: ID {frameId}.");
                }

                pendingFrames.Remove(frameId);
                if (!string.Equals(
                        metadata.frame_id,
                        frameId.ToString(CultureInfo.InvariantCulture),
                        StringComparison.Ordinal) ||
                    !string.Equals(
                        pendingFrame.CaptureTimestamp,
                        metadata.capture_timestamp,
                        StringComparison.Ordinal) ||
                    !string.Equals(pendingFrame.CameraId, metadata.camera_id, StringComparison.Ordinal) ||
                    pendingFrame.LeftWidth != metadata.left_width || pendingFrame.LeftHeight != metadata.left_height ||
                    pendingFrame.RightWidth != metadata.right_width || pendingFrame.RightHeight != metadata.right_height)
                {
                    throw new InvalidDataException($"Contextul raspunsului nu corespunde cadrului {frameId}.");
                }

                pendingLimitLogged = false;

                ReceivedFrame = new MatchedFrame(
                    frameId,
                    pendingFrame.CaptureTimestamp,
                    pendingFrame.CameraId,
                    pendingFrame.LeftWidth,
                    pendingFrame.LeftHeight,
                    pendingFrame.RightWidth,
                    pendingFrame.RightHeight,
                    pendingFrame.CameraPose,
                    metadata.left_regions ?? Array.Empty<RegionMetadata>(),
                    metadata.right_regions ?? Array.Empty<RegionMetadata>());
                FrameReceived?.Invoke(ReceivedFrame);

                if (firstFrame)
                {
                    Debug.Log($"[TCP] Primul rezultat cu regiuni primit pentru cadrul {frameId}.");
                    firstFrame = false;
                }
            }
        }
        catch (Exception e)
        {
            if (!destroyed)
                Debug.LogError($"[TCP] Receptia a esuat: {e}");
            CloseConnection();
        }
    }

    private void CloseConnection()
    {
        stream = null;
        client?.Close();
        client = null;
        pendingFrames.Clear();
        pendingLimitLogged = false;
    }

    private static uint ReadUInt32BigEndian(byte[] data, int offset)
    {
        return ((uint)data[offset] << 24) |
               ((uint)data[offset + 1] << 16) |
               ((uint)data[offset + 2] << 8) |
               data[offset + 3];
    }

    private static void WriteUInt32BigEndian(byte[] data, int offset, uint value)
    {
        data[offset] = (byte)(value >> 24);
        data[offset + 1] = (byte)(value >> 16);
        data[offset + 2] = (byte)(value >> 8);
        data[offset + 3] = (byte)value;
    }

    private void OnDestroy()
    {
        destroyed = true;
        CloseConnection();

        if (leftImage != null)
            Destroy(leftImage);
        if (rightImage != null)
            Destroy(rightImage);

    }
}
