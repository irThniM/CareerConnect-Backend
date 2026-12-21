"""Train and evaluate a local linear ranker on labeled job/profile pairs."""

import argparse
import hashlib
import json
import math
import re
import unicodedata
from pathlib import Path

HERE = Path(__file__).resolve().parent
FEATURES = ("skillCoverage", "titleOverlap")
REGULARIZATION = 0.02
STEPS = 1000
LEARNING_RATE = 0.5


def title_tokens(value):
    value = unicodedata.normalize("NFD", value.lower().replace("đ", "d"))
    value = "".join(char for char in value if unicodedata.category(char) != "Mn")
    return set(re.findall(r"[a-z0-9]+(?:\+\+|#)?", value))


def signals(job, profile):
    required = set(job["skills"])
    common_skills = len(required.intersection(profile["skills"]))
    job_tokens = title_tokens(job["title"])
    profile_tokens = title_tokens(profile["title"])
    union = job_tokens | profile_tokens
    return common_skills, (
        common_skills / len(required) if required else 0.0,
        len(job_tokens & profile_tokens) / len(union) if union else 0.0,
    )


def prepare(dataset):
    profiles = {profile["id"]: profile for profile in dataset["profiles"]}
    if len(profiles) != len(dataset["profiles"]):
        raise ValueError("Profile IDs must be unique")
    jobs = {}
    for job in dataset["jobs"]:
        rows = []
        if job["id"] in jobs:
            raise ValueError(f"Duplicate job {job['id']}")
        for profile_id, label in job["judgments"].items():
            if type(label) is not int or label not in (0, 1, 2):
                raise ValueError(f"Invalid judgment for {job['id']}/{profile_id}")
            common, features = signals(job, profiles[profile_id])
            rows.append((profile_id, label, common, features))
        if len({row[1] for row in rows}) < 2:
            raise ValueError(f"Job {job['id']} needs at least two relevance levels")
        jobs[job["id"]] = rows
    test_ids = set(dataset["testJobIds"])
    if not test_ids or not test_ids < jobs.keys():
        raise ValueError("Choose held-out test jobs and leave other jobs for training")
    return ({key: rows for key, rows in jobs.items() if key not in test_ids},
            {key: rows for key, rows in jobs.items() if key in test_ids})


def dot(weights, features):
    return sum(weight * value for weight, value in zip(weights, features, strict=True))


def train(jobs):
    # Each row says the first profile should outrank the second for this job.
    differences = [
        tuple(left - right for left, right in zip(better[3], worse[3], strict=True))
        for rows in jobs.values()
        for better in rows
        for worse in rows
        if better[1] > worse[1]
    ]
    weights = [0.0] * len(FEATURES)
    for _ in range(STEPS):
        gradient = [REGULARIZATION * weight for weight in weights]
        for difference in differences:
            loss_slope = -1.0 / (1.0 + math.exp(dot(weights, difference)))
            for index, value in enumerate(difference):
                gradient[index] += loss_slope * value / len(differences)
        weights = [weight - LEARNING_RATE * slope for weight, slope in zip(weights, gradient, strict=True)]
    return dict(zip(FEATURES, weights, strict=True)), len(differences)


def ndcg_at_five(ranked):
    def discounted_gain(labels):
        return sum((2 ** label - 1) / math.log2(index + 2) for index, label in enumerate(labels[:5]))

    labels = [row[1] for row in ranked]
    return discounted_gain(labels) / discounted_gain(sorted(labels, reverse=True))


def evaluate(jobs, weights):
    results = {}
    for job, rows in jobs.items():
        # Use the same judged pool and the same ID tie-breaker for all methods.
        methods = {
            "skillCount": lambda row: row[2],
            "equalWeights": lambda row: sum(row[3]),
            "learned": lambda row: dot(weights, row[3]),
        }
        results[job] = {}
        for method, score in methods.items():
            ranked = sorted(rows, key=lambda row: (-score(row), row[0]))
            results[job][method] = {
                "ndcgAt5": ndcg_at_five(ranked),
                "top5": [{"profile": row[0], "label": row[1]} for row in ranked[:5]],
            }
    return {
        "perJob": results,
        "meanNdcgAt5": {
            method: sum(scores[method]["ndcgAt5"] for scores in results.values()) / len(results)
            for method in next(iter(results.values()))
        },
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dataset", type=Path, default=HERE / "demo-judgments-expanded.json")
    parser.add_argument("--model", type=Path, default=HERE.parent.parent / "CareerConnect.Api" / "Ranking" / "candidate-ranker.json")
    args = parser.parse_args()
    dataset = json.loads(args.dataset.read_bytes())
    fingerprint = json.dumps(dataset, sort_keys=True, separators=(",", ":")).encode()
    training, test = prepare(dataset)
    weights, pair_count = train(training)
    model = {
        "featureVersion": 1,
        "datasetSha256": hashlib.sha256(fingerprint).hexdigest(),
        "weights": weights,
    }
    args.model.write_text(json.dumps(model, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({
        "trainJobs": list(training),
        "testJobs": list(test),
        "trainJudgments": sum(map(len, training.values())),
        "testJudgments": sum(map(len, test.values())),
        "trainPreferences": pair_count,
        **model,
        **evaluate(test, tuple(weights[name] for name in FEATURES)),
    }, indent=2))


if __name__ == "__main__":
    main()
