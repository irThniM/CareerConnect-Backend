"""Fit CareerConnect's TF-IDF/SVD encoder and evaluate on the held-out demo jobs."""

import argparse
import hashlib
import json
import math
import re
import unicodedata
from collections import Counter
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
DIMENSIONS = 24
STOP_WORDS = set("a the of and or to in with for from at on is an by as your you we our job demo ung vien cong viec va cac cua cho voi trong can mot tai nay da duoc la tu cho nay".split())


def terms(text):
    plain = unicodedata.normalize("NFD", text[:4500]).replace("Đ", "d").replace("đ", "d")
    plain = "".join(ch for ch in plain if unicodedata.category(ch) != "Mn").lower()
    words = [word for word in re.findall(r"[a-z0-9]+(?:\+\+|#)?", plain)
             if word not in STOP_WORDS and len(word) > 1 and not word.isdigit() and len(word) <= 40]
    result = Counter(words)
    result.update(left + " " + right for left, right in zip(words, words[1:]))
    result.update("~" + token[i:i + 3] for word in words for token in ["^" + word + "$"] for i in range(len(token) - 2))
    return result


def text(row):
    return " ".join([row["title"], row["title"], ", ".join(row["skills"]), row.get("summary", row.get("evidence", ""))])


def normalize(vector):
    norm = np.linalg.norm(vector)
    return vector / norm if norm > 1e-10 else vector


def ndcg(rows):
    def gain(labels):
        return sum((2 ** label - 1) / math.log2(index + 2) for index, label in enumerate(labels[:5]))
    labels = [label for _, label in sorted(rows, key=lambda row: -row[0])]
    ideal = gain(sorted(labels, reverse=True))
    return gain(labels) / ideal if ideal else None


def train(dataset):
    train_jobs = [job for job in dataset["jobs"] if job["id"] not in dataset["testJobIds"]]
    test_jobs = [job for job in dataset["jobs"] if job["id"] in dataset["testJobIds"]]
    training_rows = dataset["profiles"] + train_jobs
    documents = [terms(text(row)) for row in training_rows]
    frequency = Counter(term for doc in documents for term in doc)
    vocabulary = sorted(term for term, count in frequency.items()
                        if count >= (2 if term.startswith("~") else 1))
    if len(documents) <= DIMENSIONS or len(vocabulary) <= DIMENSIONS or not test_jobs:
        raise ValueError("Need more distinct training documents and a held-out group of jobs.")
    indices = {term: i for i, term in enumerate(vocabulary)}
    idf = np.array([1 + math.log((len(documents) + 1) / (frequency[term] + 1)) for term in vocabulary])
    idf = np.array([value * (0.28 if term.startswith("~") else 0.72 if " " in term else 1)
                    for term, value in zip(vocabulary, idf)])

    def tfidf(doc):
        vector = np.zeros(len(vocabulary))
        for term, count in doc.items():
            index = indices.get(term)
            if index is not None:
                vector[index] = (1 + math.log(count)) * idf[index]
        return normalize(vector)

    _, _, components = np.linalg.svd(np.array([tfidf(doc) for doc in documents]), full_matrices=False)
    basis = components[:DIMENSIONS]
    # Make output deterministic with respect to the arbitrary sign of each component.
    for component in basis:
        if component[np.abs(component).argmax()] < 0:
            component *= -1

    def encode(row):
        return normalize(basis @ tfidf(terms(text(row))))

    profiles = {row["id"]: encode(row) for row in dataset["profiles"]}

    def scored(jobs):
        return {job["id"]: sorted([(round(100 * max(0, float(encode(job) @ profiles[id]))), label, id)
                                    for id, label in job["judgments"].items()], key=lambda row: row[2])
                for job in jobs}

    training_scores, test_scores = scored(train_jobs), scored(test_jobs)
    pairs = [row for rows in training_scores.values() for row in rows]
    positives = sum(label > 0 for _, label, _ in pairs)
    negatives = len(pairs) - positives
    if not positives or not negatives:
        raise ValueError("Provide both relevant and irrelevant training pairs for the cutoff.")

    def balanced_accuracy(cutoff):
        return (sum(score >= cutoff and label > 0 for score, label, _ in pairs) / positives
                + sum(score < cutoff and label == 0 for score, label, _ in pairs) / negatives) / 2

    cutoff = max(range(5, 96), key=lambda value: (balanced_accuracy(value), -value))
    by_profile = {}
    for rows in test_scores.values():
        for score, label, profile_id in rows:
            by_profile.setdefault(profile_id, []).append((score, label))
    values = [value for rows in by_profile.values() if len(rows) >= 2 and any(label == 0 for _, label in rows)
              if (value := ndcg(rows)) is not None]
    findings = {"dimensions": DIMENSIONS, "documents": len(documents), "vocabulary": len(vocabulary),
                "minimumSimilarity": cutoff, "trainBalancedAccuracy": balanced_accuracy(cutoff),
                "heldOutJobs": len(test_jobs), "evaluatedProfiles": len(values),
                "profileToJobNdcgAt5": sum(values) / len(values) if values else None}
    artifact = {"dimensions": DIMENSIONS, "minimumSimilarity": cutoff, "terms": vocabulary,
                "weights": idf.round(8).tolist(), "projection": basis.T.round(8).tolist()}
    data = json.dumps(artifact, separators=(",", ":"), sort_keys=True).encode()
    artifact["version"] = "tfidf-svd-v1-" + hashlib.sha256(data).hexdigest()[:16]
    return artifact, findings


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dataset", type=Path, default=HERE / "demo-judgments-expanded.json")
    parser.add_argument("--model", type=Path, default=HERE.parent.parent / "CareerConnect.Infrastructure" / "Ai" / "Models" / "careerconnect-embedding.json")
    args = parser.parse_args()
    model, evaluation = train(json.loads(args.dataset.read_text(encoding="utf-8")))
    args.model.parent.mkdir(parents=True, exist_ok=True)
    args.model.write_text(json.dumps(model, separators=(",", ":")) + "\n", encoding="utf-8")
    print(json.dumps({"version": model["version"], **evaluation}, indent=2))
