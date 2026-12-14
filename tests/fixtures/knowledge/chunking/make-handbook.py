"""Writes handbook.md, the chunker's golden-test input (deterministic: fixed seed)."""
import random

rng = random.Random(42)
subjects = ["The keeper", "Each volunteer", "The harbor crew", "A visiting engineer", "The night watch", "Our foundation",
            "The weather station", "Every inspector", "The supply boat", "The archive team"]
verbs = ["checks", "records", "repairs", "inspects", "replaces", "cleans", "reports", "measures", "documents", "tests"]
objects = ["the lamp housing", "the fog signal", "the brass fittings", "the lens gears", "the logbook", "the radio mast",
           "the storm shutters", "the oil reserve", "the stair railing", "the solar panels"]
tails = ["before sunrise", "after every storm", "on the first Monday of the month", "when the wind exceeds forty knots",
         "during the winter season", "with a soft cotton cloth", "according to the manual", "twice a week",
         "under supervision", "while the tide is low"]

def sentence():
    s = f"{rng.choice(subjects)} {rng.choice(verbs)} {rng.choice(objects)} {rng.choice(tails)}"
    if rng.random() < 0.3:
        s += f", and {rng.choice(subjects).lower()} {rng.choice(verbs)} {rng.choice(objects)}"
    return s + rng.choice([".", ".", ".", "!", "?"])

def paragraph(n):
    return " ".join(sentence() for _ in range(n))

out = []
out.append("<!-- PAGE 1 -->\n")
out.append("# Lighthouse Operations Handbook\n")
out.append(paragraph(4) + "\n")
out.append("## Daily duties\n")
for _ in range(6):
    out.append(paragraph(rng.randint(3, 7)) + "\n")
out.append("### Checklist\n")
out.append("\n".join(f"- {sentence()}" for _ in range(12)) + "\n")
out.append("<!-- PAGE 2 -->\n")
out.append("## Equipment\n")
out.append(paragraph(5) + "\n")
out.append("| Item | Interval | Owner |\n| --- | --- | --- |\n" + "\n".join(
    f"| {rng.choice(objects)} | {rng.choice(tails)} | {rng.choice(subjects)} |" for _ in range(10)) + "\n")
for _ in range(4):
    out.append(paragraph(rng.randint(4, 8)) + "\n")
out.append("```python\n" + "\n".join(f"def check_{i}(station):\n    return station.inspect('{rng.choice(objects)}')\n" for i in range(6)) + "```\n")
out.append(paragraph(3) + "\n")
out.append("<!-- PAGE 3 -->\n")
out.append("## Incident log\n")
# One very long sentence without punctuation, split at word boundaries.
out.append(" ".join(f"{rng.choice(subjects).lower()} {rng.choice(verbs)} {rng.choice(objects)} {rng.choice(tails)}" for _ in range(40)) + "\n")
for _ in range(5):
    out.append(paragraph(rng.randint(4, 8)) + "\n")
out.append("## Appendix\n")
out.append("```text\n" + "\n".join(f"{i:04d} {rng.choice(objects)} {rng.choice(tails)}" for i in range(120)) + "\n```\n")
out.append("### Empty section\n")
out.append("#### Contact\n")
out.append("Write to the harbor office.\n")

with open("handbook.md", "w", encoding="utf-8") as f:
    f.write("\n".join(out))
