import socket
import struct
import json
from dataclasses import dataclass
import cv2
import numpy as np
from .constants import MAX_FRAME_BYTES, MAX_METADATA_BYTES, MAX_PACKET_BYTES


@dataclass(frozen=True)
class FrameMessage:
    """A frame and its original metadata travel together through processing."""

    frame_id: str
    metadata: dict[str, object]
    left_frame: np.ndarray
    right_frame: np.ndarray


def receive_exact(conn: socket.socket, size: int) -> bytearray:
    """Citeste exact size bytes sau semnaleaza deconectarea."""
    data = bytearray()

    while len(data) < size:
        chunk = conn.recv(size - len(data))

        if not chunk:
            raise EOFError("Clientul s-a deconectat")

        data.extend(chunk)

    return data

def receive_frame(conn: socket.socket) -> FrameMessage:
    packet_length = struct.unpack("!I", receive_exact(conn, 4))[0]
    if not 4 < packet_length <= MAX_PACKET_BYTES:
        raise ValueError(f"Lungime pachet invalida: {packet_length}")

    metadata_length = struct.unpack("!I", receive_exact(conn, 4))[0]
    if not 0 < metadata_length <= MAX_METADATA_BYTES or metadata_length > packet_length - 4:
        raise ValueError(f"Lungime metadata invalida: {metadata_length}")

    metadata_bytes = receive_exact(conn, metadata_length)
    try:
        metadata = json.loads(metadata_bytes.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as error:
        raise ValueError("Metadata nu este JSON UTF-8 valid") from error

    left_length = metadata.get("left_length")
    right_length = metadata.get("right_length")
    left_width = metadata.get("left_width")
    left_height = metadata.get("left_height")
    right_width = metadata.get("right_width")
    right_height = metadata.get("right_height")
    image_length = packet_length - 4 - metadata_length
    if not 0 < image_length <= MAX_FRAME_BYTES * 2:
        raise ValueError(f"Lungime JPEG invalida: {image_length}")

    if not isinstance(metadata, dict):
        raise ValueError("Metadata trebuie sa fie un obiect JSON")
    frame_id = metadata.get("frame_id")
    if (metadata.get("type") != "frame" or
            not isinstance(frame_id, str) or not frame_id.isdecimal() or
            not 0 < int(frame_id) <= 0xFFFFFFFFFFFFFFFF or
            not isinstance(metadata.get("capture_timestamp"), str) or
            not metadata["capture_timestamp"] or
            not isinstance(metadata.get("camera_id"), str) or
            not metadata["camera_id"] or
            type(left_width) is not int or left_width <= 0 or
            type(left_height) is not int or left_height <= 0 or
            type(right_width) is not int or right_width <= 0 or
            type(right_height) is not int or right_height <= 0 or
            type(left_length) is not int or not 0 < left_length <= MAX_FRAME_BYTES or
            type(right_length) is not int or not 0 < right_length <= MAX_FRAME_BYTES or
            left_length + right_length != image_length):
        raise ValueError("Metadata cadru invalida sau incompleta")

    left_payload = receive_exact(conn, left_length)
    right_payload = receive_exact(conn, right_length)
    left_frame = cv2.imdecode(
        np.frombuffer(left_payload, dtype=np.uint8),
        cv2.IMREAD_COLOR,
    )
    right_frame = cv2.imdecode(
        np.frombuffer(right_payload, dtype=np.uint8),
        cv2.IMREAD_COLOR,
    )

    if left_frame is None or right_frame is None:
        raise ValueError("Datele primite nu reprezinta imagini valide")
    if (left_frame.shape[1] != left_width or left_frame.shape[0] != left_height or
            right_frame.shape[1] != right_width or right_frame.shape[0] != right_height):
        raise ValueError("Dimensiunile JPEG nu corespund metadata-ului")

    return FrameMessage(frame_id=frame_id, metadata=metadata, left_frame=left_frame, right_frame=right_frame)
