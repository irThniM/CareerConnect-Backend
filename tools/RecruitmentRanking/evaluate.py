"""Evaluate frozen CareerConnect artifacts on labeled demo jobs without retraining."""

import argparse
import hashlib
import json
import math
from collections import defaultdict
from pathlib import Path

import numpy as np

from train import FEATURES, dot, evaluate, prepare
from train_embedding import HERE, normalize, terms, text


def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def encoder(model):
    term_indices = {term: index for index, term in enumerate(model["terms"])}
    projection = np.asarray(model["projection"], dtype=float)
    weights = np.asarray(model["weights"], dtype=float)

    def encode(row):
        weighted_terms = np.zeros(len(weights))
        for term, count in terms(text(row)).items():
            index = term_indices.get(term)
            if index is not None:
                weighted_terms[index] = (1 + math.log(count)) * weights[index]
        vector = normalize(weighted_terms @ projection)
        return vector if np.any(vector) else None

    return encode


def ndcg_at_five(ranked, ideal):
    def gain(labels):
        return sum((2 ** label - 1) / math.log2(index + 2)
                   for index, label in enumerate(labels[:5]))

    return gain(ranked) / gain(sorted(ideal, reverse=True))


def score_at_cutoff(rows, cutoff):
    tp = fp = fn = tn = 0
    for score, label in rows:
        passes = score is not None and score >= cutoff
        relevant = label > 0
        tp += passes and relevant
        fp += passes and not relevant
        fn += not passes and relevant
        tn += not passes and not relevant
    return {
        "truePositive": tp, "falsePositive": fp, "falseNegative": fn, "trueNegative": tn,
        "precision": tp / (tp + fp) if tp + fp else None,
        "recall": tp / (tp + fn) if tp + fn else None,
    }


def mean(values):
    return sum(values) / len(values) if values else None


def evaluate_frozen(dataset, embedding, ranker, excluded_jobs):
    _, test = prepare(dataset)
    test = {key: rows for key, rows in test.items() if key not in excluded_jobs}
    if not test:
        raise ValueError("No held-out jobs remain after exclusions.")
    encode = encoder(embedding)
    profiles = {profile["id"]: encode(profile) for profile in dataset["profiles"]}
    jobs = {job["id"]: encode(job) for job in dataset["jobs"] if job["id"] in test}
    weights = tuple(ranker["weights"][name] for name in FEATURES)
    cutoff = embedding["minimumSimilarity"]
    by_profile = defaultdict(list)
    default_results = {}
    learned_results = []
    similarities = []
    for job_id, rows in test.items():
        job_vector = jobs[job_id]
        ranked_rows = []
        for profile_id, label, common, features in rows:
            profile_vector = profiles[profile_id]
            cosine = None if job_vector is None or profile_vector is None else float(job_vector @ profile_vector)
            points = None if cosine is None else round(100 * min(1, max(0, cosine)))
            similarities.append((points, label))
            by_profile[profile_id].append((job_id, points, label))
            ranked_rows.append((profile_id, label, common, cosine, dot(weights, features)))
        ideal = [row[1] for row in ranked_rows]
        eligible = [row for row in ranked_rows if row[2] > 0 or row[3] is not None and row[3] >= cutoff / 100]
        default_top = sorted(eligible, key=lambda row: (-row[2], -(row[3] if row[3] is not None else -2), row[0]))[:5]
        default_results[job_id] = {
            "ndcgAt5": ndcg_at_five([row[1] for row in default_top], ideal),
            "top5": [{"profile": row[0], "label": row[1], "matchedSkills": row[2]} for row in default_top],
        }
        learned_top = sorted((row for row in ranked_rows if row[4] > 0), key=lambda row: (-row[4], row[0]))
        learned_results.append(ndcg_at_five([row[1] for row in learned_top], ideal))

    profile_results = []
    for rows in by_profile.values():
        labels = [label for _, _, label in rows]
        if 0 not in labels or not any(labels):
            continue
        top = sorted((row for row in rows if row[1] is not None and row[1] >= cutoff),
                     key=lambda row: (-row[1], row[0]))
        profile_results.append(ndcg_at_five([row[2] for row in top], labels))

    return {
        "embeddingVersion": embedding["version"], "similarityCutoff": cutoff,
        "rankerDatasetSha256": ranker["datasetSha256"], "rankerWeights": ranker["weights"],
        "testJobs": len(test), "judgedPairs": len(similarities),
        "nonEmptyVectorPairs": sum(score is not None for score, _ in similarities),
        "candidateToJob": {"evaluatedProfiles": len(profile_results),
                           "meanNdcgAt5": mean(profile_results),
                           "threshold": score_at_cutoff(similarities, cutoff)},
        "employerToCandidate": {
            "skillCountOnlyNdcgAt5": evaluate(test, weights)["meanNdcgAt5"]["skillCount"],
            "defaultNdcgAt5": mean([row["ndcgAt5"] for row in default_results.values()]),
            "learnedNdcgAt5": mean(learned_results),
            "defaultPerJob": default_results,
        },
    }


def main():
    backend = HERE.parent.parent
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dataset", type=Path, default=HERE / "demo-judgments-expanded.json")
    parser.add_argument("--embedding", type=Path, default=backend / "CareerConnect.Infrastructure/Ai/Models/careerconnect-embedding.json")
    parser.add_argument("--ranker", type=Path, default=backend / "CareerConnect.Api/Ranking/candidate-ranker.json")
    parser.add_argument("--exclude-dataset", type=Path, help="Exclude every job present in this additional dataset.")
    args = parser.parse_args()
    dataset = load(args.dataset)
    excluded = {job["id"] for job in load(args.exclude_dataset)["jobs"]} if args.exclude_dataset else set()
    result = evaluate_frozen(dataset, load(args.embedding), load(args.ranker), excluded)
    result["dataset"] = args.dataset.name
    result["datasetFileSha256"] = hashlib.sha256(args.dataset.read_bytes()).hexdigest()
    print(json.dumps(result, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
