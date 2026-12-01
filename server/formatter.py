import configparser
import json
import logging
import os
import time
from pathlib import Path
from threading import Semaphore
import re
import requests
from threading import Lock
import math
from collections import Counter

logger = logging.getLogger(__name__)

BASE_DIR = Path(__file__).resolve().parent

config = configparser.ConfigParser()
config.read(BASE_DIR / "configOllama.ini", encoding="utf-8")

MODEL_API = config["server"]["model_api"]

FORMATTER_MODEL = config["server"].get(
    "formatter_model",
    "qwen2.5:3b"
)

FORMATTER_GATE = Semaphore(
    config["server"].getint("formatter_parallel", fallback=1)
)
FEEDBACK_LOCK = Lock()

session = requests.Session()
session.trust_env = False


class FormatterBusy(Exception):
    pass


class FormattingFailed(Exception):
    pass


class FormatterConfigurationError(Exception):
    pass


FORMATTER_TYPES = frozenset({
    "book",
    "journal",
    "proceedings",
    "patent",
    "standard",
    "law",
    "dissertation",
    "website",
    "webpage"
})


def load_formatting_prompt(
    language: str,
    source_type: str,
    template_id: str
) -> str:

    if language not in ("RU", "EN"):
        raise FormatterConfigurationError(
            "Unsupported language"
        )

    if source_type not in FORMATTER_TYPES:
        raise FormatterConfigurationError(
            "Unsupported source type"
        )

    if template_id not in ("default", "test", "strict"):
        raise FormatterConfigurationError(
            "Unsupported template"
        )

    lang = language.lower()

    common_path = (
        BASE_DIR / "common" / f"common_{lang}.txt"
    )

    specific_path = (
        BASE_DIR
        / "formatter"
        / template_id
        / source_type
        / f"{lang}.txt"
    )

    for path in (common_path, specific_path):
        if not path.is_file():
            raise FormatterConfigurationError(
                f"Prompt not found: {path}"
            )

    common_prompt = common_path.read_text(
        encoding="utf-8"
    )

    specific_prompt = specific_path.read_text(
        encoding="utf-8"
    )

    if not common_prompt.strip() or not specific_prompt.strip():
        raise FormatterConfigurationError(
            "Formatting prompt is empty"
        )

    return (
        common_prompt
        + "\n\n"
        + specific_prompt
    )


NAME = r"[А-Яа-яЁёA-Za-z][А-Яа-яЁёA-Za-z-]*"
INITIALS = r"(?P<initials>(?:[А-ЯЁA-Z]\s*\.\s*){2})"


INITIALS_FIRST = re.compile(
    rf"(?<!\w){INITIALS}(?P<surname>{NAME})\b"
)

SURNAME_FIRST = re.compile(
    rf"^\s*(?P<surname>{NAME}),\s*{INITIALS}(?!\w)"
)

def restore_surnames_by_initials(
    source_text: str,
    formatted_text: str
) -> str:

    def initials_key(value: str) -> str:
        return "".join(re.findall(r"[А-ЯЁA-Z]", value))

    source_names = {}

    for pattern in (INITIALS_FIRST, SURNAME_FIRST):
        for match in pattern.finditer(source_text):
            key = initials_key(match.group("initials"))
            surname = match.group("surname")

            source_names.setdefault(key, set()).add(surname)

    known_names = {
        key: next(iter(surnames))
        for key, surnames in source_names.items()
        if len(surnames) == 1
    }

    def replace_match(match):
        key = initials_key(match.group("initials"))
        original = known_names.get(key)

        if original is None:
            return match.group(0)

        generated = match.group("surname")

        if generated == original:
            return match.group(0)

        start, end = match.span("surname")

        relative_start = start - match.start()
        relative_end = end - match.start()

        return (
            match.group(0)[:relative_start]
            + original
            + match.group(0)[relative_end:]
        )

    formatted_text = INITIALS_FIRST.sub(
        replace_match,
        formatted_text
    )

    formatted_text = SURNAME_FIRST.sub(
        replace_match,
        formatted_text
    )

    return formatted_text

def save_feedback(
    template_id: str,
    source_type: str,
    language: str,
    user_id: int,
    original_text: str,
    model_output: str,
    expected_output: str
) -> None:

    if template_id not in ("default", "test", "strict"):
        raise FormatterConfigurationError("Неизвестный шаблон")

    if source_type not in FORMATTER_TYPES:
        raise FormatterConfigurationError("Неизвестный тип источника")

    if language not in ("RU", "EN"):
        raise FormatterConfigurationError("Неизвестный язык")

    user_id = int(user_id)

    if user_id <= 0:
        raise ValueError("Некорректный ID пользователя")

    feedback_dir = (
        BASE_DIR
        / "formatter"
        / template_id
        / source_type
        / "feedback"
        / str(user_id)
    )

    with FEEDBACK_LOCK:
        feedback_dir.mkdir(
            parents=True,
            exist_ok=True
        )

        # Оба файла существуют с первого обращения пользователя
        for lang in ("ru", "en"):
            (feedback_dir / f"{lang}.txt").touch(
                exist_ok=True
            )

        target_path = (
            feedback_dir / f"{language.lower()}.txt"
        )

        entry = (
            "========================================\n"
            "ВХОД:\n"
            f"{original_text}\n\n"
            "ОТВЕТ МОДЕЛИ:\n"
            f"{model_output}\n\n"
            "ИСПРАВЛЕНИЕ РЕДАКТОРА:\n"
            f"{expected_output}\n"
            "========================================\n\n"
        )

        with target_path.open(
            "a",
            encoding="utf-8"
        ) as file:
            file.write(entry)
FEEDBACK_LIMIT = 3
FEEDBACK_SEPARATOR = "========================================"


def load_feedback_examples(
    template_id: str,
    source_type: str,
    language: str,
    user_id: int,
    source_text: str
) -> str:
    if template_id not in ("default", "test", "strict"):
        raise FormatterConfigurationError("Неизвестный шаблон")

    if source_type not in FORMATTER_TYPES:
        raise FormatterConfigurationError("Неизвестный тип источника")

    if language not in ("RU", "EN"):
        raise FormatterConfigurationError("Неизвестный язык")

    if int(user_id) <= 0:
        raise ValueError("Некорректный ID пользователя")

    feedback_path = (
        BASE_DIR
        / "formatter"
        / template_id
        / source_type
        / "feedback"
        / str(int(user_id))
        / f"{language.lower()}.txt"
    )

    if not feedback_path.is_file():
        return ""

    with FEEDBACK_LOCK:
        text = feedback_path.read_text(encoding="utf-8")

    if not text.strip():
        return ""

    examples = []

    for block in text.split(FEEDBACK_SEPARATOR):
        if "ВХОД:\n" not in block:
            continue

        try:
            original = block.split(
                "ВХОД:\n", 1
            )[1].split(
                "\n\nОТВЕТ МОДЕЛИ:\n", 1
            )[0].strip()

            expected = block.split(
                "ИСПРАВЛЕНИЕ РЕДАКТОРА:\n", 1
            )[1].strip()

        except IndexError:
            continue

        if original and expected:
            examples.append((original, expected))

    if not examples:
        return ""

    similar_examples = find_similar_feedback(
        source_text=source_text,
        examples=examples,
        limit=FEEDBACK_LIMIT
    )

    if not similar_examples:
        return ""

    lines = [
        "ПЕРСОНАЛЬНЫЕ ПРИМЕРЫ ОФОРМЛЕНИЯ",
        "Ниже приведены исправления данного редактора.",
        "Примеры выбраны по сходству с текущей записью.",
        "Они показывают предпочтительное оформление,",
        "но не разрешают придумывать или изменять факты.",
        "Не копируй авторов, заглавия, годы и издательства",
        "из примеров в текущую запись.",
        "",
    ]

    for number, (original, expected, score) in enumerate(
        similar_examples,
        1
    ):
        lines.extend([
            f"ПРИМЕР {number}",
            "Вход:",
            original,
            "Правильный выход:",
            expected,
            "",
        ])

    return "\n".join(lines)

def find_similar_feedback(
    source_text: str,
    examples: list[tuple[str, str]],
    limit: int = 3
) -> list[tuple[str, str, float]]:

    if not examples:
        return []

    def tokenize(text: str) -> list[str]:
        return re.findall(
            r"[^\W_]+",
            text.casefold(),
            flags=re.UNICODE
        )

    documents = [
        Counter(tokenize(original))
        for original, _ in examples
    ]

    query = Counter(tokenize(source_text))

    if not query:
        return []

    document_frequency = Counter()

    for document in documents:
        document_frequency.update(document.keys())

    total = len(documents)

    def vectorize(tokens: Counter) -> dict[str, float]:
        return {
            word: count * (
                math.log(
                    (total + 1) /
                    (document_frequency.get(word, 0) + 1)
                ) + 1
            )
            for word, count in tokens.items()
        }

    query_vector = vectorize(query)
    query_norm = math.sqrt(
        sum(value ** 2 for value in query_vector.values())
    )

    if not query_norm:
        return []

    scored = []

    for (original, expected), document in zip(
        examples,
        documents
    ):
        document_vector = vectorize(document)

        dot_product = sum(
            query_vector.get(word, 0) * weight
            for word, weight in document_vector.items()
        )

        document_norm = math.sqrt(
            sum(value ** 2 for value in document_vector.values())
        )

        if not document_norm:
            continue

        similarity = dot_product / (
            query_norm * document_norm
        )

        if similarity >= 0.10:
            scored.append((
                original,
                expected,
                similarity
            ))

    scored.sort(
        key=lambda item: item[2],
        reverse=True
    )

    return scored[:limit]
def format_source(
    source_text: str,
    language: str,
    source_type: str,
    template_id: str,
    request_id: str,
    user_id: int
) -> tuple[str, bool]:

    system_prompt_used = load_formatting_prompt(
        language,
        source_type,
        template_id
    )
    feedback_prompt = load_feedback_examples(
        template_id=template_id,
        source_type=source_type,
        language=language,
        user_id=user_id,
        source_text=source_text
    )

    if feedback_prompt:
        system_prompt_used += "\n\n" + feedback_prompt

        logger.info(
            "[%s] FEEDBACK_APPLIED user_id=%s "
            "template=%s type=%s language=%s",
            request_id,
            user_id,
            template_id,
            source_type,
            language
        )

    if not FORMATTER_GATE.acquire(timeout=60):
        raise FormatterBusy("Очередь форматирования переполнена")
    system_prompt_used += """

    ФОРМАТ ОТВЕТА — ОБЯЗАТЕЛЬНО JSON.

    Верни JSON-объект с двумя полями:
    - result: строка с отформатированной записью;
    - missing_data: boolean.

    missing_data = false:
    если сведений достаточно для оформления записи,
    включая случай, когда вход уже оформлен правильно.

    missing_data = true:
    если отсутствуют сведения, необходимые для
    оформления выбранного типа источника.

    Не считай отсутствие необязательных элементов ошибкой.
    Не придумывай недостающие сведения.
    При missing_data = true сохрани в result лучший доступный
    вариант записи, используя все известные сведения.

    Не возвращай пояснения, Markdown или дополнительные поля.
    """
    try:
        wrapped_text = f"LANG={language}\n{source_text}"

        payload = {
            "model": FORMATTER_MODEL,
            "think": False,
            "messages": [
                {
                    "role": "system",
                    "content": system_prompt_used
                },
                {
                    "role": "user",
                    "content": wrapped_text
                }
            ],
            "stream": False,
            "format": {
                "type": "object",
                "properties": {
                    "result": {
                        "type": "string"
                    },
                    "missing_data": {
                        "type": "boolean"
                    }
                },
                "required": [
                    "result",
                    "missing_data"
                ],
                "additionalProperties": False
            },
            "options": {
                "temperature": 0
            }
        }

        body = json.dumps(
            payload,
            ensure_ascii=False
        ).encode("utf-8")

        logger.info(
            "[%s] FORMAT_START model=%s type=%s "
            "language=%s template=%s sys_chars=%s",
            request_id,
            FORMATTER_MODEL,
            source_type,
            language,
            template_id,
            len(system_prompt_used)
        )

        t0 = time.perf_counter()

        response = requests.post(
            MODEL_API,
            data=body,
            headers={"Content-Type": "application/json"},
            timeout=(5, 240)
        )

        dt = time.perf_counter() - t0

        logger.info(
            "[%s] FORMAT_END model=%s status=%s "
            "duration_ms=%.0f",
            request_id,
            FORMATTER_MODEL,
            response.status_code,
            dt * 1000
        )

        response.raise_for_status()

        result = response.json()

        logger.info(
            "[%s] FORMAT_STATS "
            "prompt_tokens=%s output_tokens=%s "
            "prompt_eval_ms=%.0f eval_ms=%.0f load_ms=%.0f",
            request_id,
            result.get("prompt_eval_count"),
            result.get("eval_count"),
            (result.get("prompt_eval_duration") or 0) / 1_000_000,
            (result.get("eval_duration") or 0) / 1_000_000,
            (result.get("load_duration") or 0) / 1_000_000
        )

        message = result.get("message") or {}
        content = (message.get("content") or "").strip()

        if not content:
            raise FormattingFailed(
                "Модель форматирования вернула пустой ответ"
            )

        try:
            parsed = json.loads(content)
        except (json.JSONDecodeError, TypeError) as exc:
            raise FormattingFailed(
                "Модель вернула некорректный JSON"
            ) from exc

        formatted_text = parsed.get("result")
        missing_data = parsed.get("missing_data")

        if not isinstance(formatted_text, str):
            raise FormattingFailed(
                "Некорректное поле result"
            )

        if not isinstance(missing_data, bool):
            raise FormattingFailed(
                "Некорректное поле missing_data"
            )
        if language == "RU" and formatted_text:
            corrected = restore_surnames_by_initials(
                source_text,
                formatted_text
            )

            if corrected != formatted_text:
                logger.warning(
                    "[%s] Исправлены фамилии по исходным инициалам",
                    request_id
                )

            formatted_text = corrected

        logger.info(
            "[%s] FORMAT_RESULT missing_data=%s",
            request_id,
            missing_data
        )

        return formatted_text, missing_data

    finally:
        FORMATTER_GATE.release()