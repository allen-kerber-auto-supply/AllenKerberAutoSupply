import importlib.util
import json
import math
import unittest
from datetime import date, datetime, timezone

from train import (
    FEATURE_COLUMNS,
    MANUAL_FEEDBACK_SAMPLE_WEIGHT,
    PREDICTION_OUTCOME_SAMPLE_WEIGHT,
    _apply_generated_explanations,
    _customers_requiring_explanations,
    _fit_training_model,
    _model_calculation_breakdown,
    _model_explanation_factors,
    _prediction_outcome_examples_from_rows,
    _top_decile_metrics,
    describe_activity_signals,
    evaluate_holdout,
    make_model,
    partition_training_examples,
    score_customers,
    _training_examples_from_rows,
)


class FixedProbabilityModel:
    def __init__(self, scores):
        self.scores = scores

    def predict_proba(self, feature_matrix):
        return [[1 - score, score] for score in self.scores]


class RecordingModel:
    def fit(self, features, labels, **parameters):
        self.features = features
        self.labels = labels
        self.parameters = parameters


class RetentionScoringTests(unittest.TestCase):
    def test_score_customers_ranks_by_model_probability_and_reports_yoy_decline(self):
        customers = [
            self.customer(number, current_count=10 - number, prior_count=10)
            for number in range(1, 11)
        ]
        scores = [0.1, 0.9, 0.4, 0.8, 0.3, 0.7, 0.2, 0.6, 0.5, 0.05]

        recommendations = score_customers(FixedProbabilityModel(scores), customers)

        self.assertEqual(2, recommendations[0]["customerNumber"])
        self.assertEqual("high", recommendations[0]["priority"])
        self.assertEqual(1, recommendations[0]["rank"])
        self.assertEqual(0.9, recommendations[0]["estimatedRisk"])
        self.assertAlmostEqual(0.2, recommendations[0]["yearOverYearDeclineScore"])
        self.assertEqual(4, recommendations[1]["customerNumber"])
        self.assertEqual("monitor", recommendations[1]["priority"])

    def test_score_customers_ranks_accounts_with_prior_year_baseline_first(self):
        customers = [
            self.customer(1, current_count=1, prior_count=1),
            self.customer(2, current_count=0, prior_count=0),
        ]

        recommendations = score_customers(
            FixedProbabilityModel([0.6, 0.99]),
            customers,
        )

        self.assertEqual(1, recommendations[0]["customerNumber"])
        self.assertEqual(0.6, recommendations[0]["estimatedRisk"])
        self.assertEqual(2, recommendations[1]["customerNumber"])
        self.assertEqual(0.99, recommendations[1]["estimatedRisk"])

    def test_admin_review_does_not_override_model_ranking(self):
        customers = [
            self.customer(1, current_count=1, prior_count=1),
            self.customer(2, current_count=1, prior_count=1),
        ]

        recommendations = score_customers(
            FixedProbabilityModel([0.99, 0.1]),
            customers,
            {1},
        )

        self.assertEqual(1, recommendations[0]["customerNumber"])
        self.assertEqual("high", recommendations[0]["priority"])
        self.assertTrue(recommendations[0]["reviewedNotRisky"])
        self.assertEqual(0.99, recommendations[0]["estimatedRisk"])
        self.assertIn(
            "Sales Admin review recorded as a low-weight training signal",
            recommendations[0]["signals"],
        )
        self.assertEqual(2, recommendations[1]["customerNumber"])
        self.assertEqual(0.1, recommendations[1]["estimatedRisk"])

    def test_holdout_top_decile_uses_the_same_baseline_first_order(self):
        baseline_customer = self.customer(1, current_count=1, prior_count=1)
        no_baseline_customer = self.customer(2, current_count=0, prior_count=0)
        examples = [
            {
                "cutoff_date": datetime(2026, 8, 1, tzinfo=timezone.utc),
                "customer_number": customer["customer_number"],
                "features": customer["features"],
            }
            for customer in (baseline_customer, no_baseline_customer)
        ]

        top_count, at_risk_count, precision, recall, lift = _top_decile_metrics(
            examples,
            [True, False],
            [0.6, 0.99],
        )

        self.assertEqual(1, top_count)
        self.assertEqual(1, at_risk_count)
        self.assertEqual(1.0, precision)
        self.assertEqual(1.0, recall)
        self.assertEqual(2.0, lift)

    def test_describe_activity_signals_identifies_year_over_year_declines(self):
        customer = self.customer(
            41,
            current_count=0,
            prior_count=2,
            current_amount=0,
            prior_amount=1200,
            current_calls=0,
            prior_calls=2,
        )

        signals = describe_activity_signals(customer)

        self.assertIn("Invoice count down 100% vs same 90-day period last year", signals)
        self.assertIn("Invoice spend down 100% vs same 90-day period last year", signals)
        self.assertIn("Completed calls down 100% vs same 90-day period last year", signals)

    def test_describe_activity_signals_reports_missing_year_over_year_baseline(self):
        customer = self.customer(42, current_count=0, prior_count=0)

        signals = describe_activity_signals(customer)

        self.assertIn("No invoice baseline in the same 90-day period last year", signals)

    def test_partition_training_examples_uses_two_recent_months_and_purges_two(self):
        examples = [
            {"cutoff_date": datetime(year, month, 1, tzinfo=timezone.utc)}
            for year, month in (
                [(2025, 11), (2025, 12)]
                + [(2026, month) for month in range(1, 10)]
            )
        ]

        split = partition_training_examples(examples)

        self.assertEqual(date(2026, 5, 1), split["training_cutoff_end"])
        self.assertEqual(date(2026, 6, 1), split["purge_start"])
        self.assertEqual(date(2026, 7, 1), split["purge_end"])
        self.assertEqual(date(2026, 8, 1), split["holdout_start"])
        self.assertEqual(date(2026, 9, 1), split["holdout_end"])
        self.assertEqual(7, len(split["training"]))
        self.assertEqual(2, len(split["purged"]))
        self.assertEqual(2, len(split["holdout"]))

    def test_partition_training_examples_rejects_too_little_history(self):
        examples = [
            {"cutoff_date": datetime(2026, month, 1, tzinfo=timezone.utc)}
            for month in (8, 9)
        ]

        with self.assertRaisesRegex(ValueError, "at least three cutoff months"):
            partition_training_examples(examples)

    def test_training_examples_from_rows_preserves_not_risky_feedback_label(self):
        row = {
            "cutoff_date": datetime(2026, 12, 1, tzinfo=timezone.utc),
            "customer_number": 41,
            "at_risk_90d": False,
            "average_call_duration_minutes_last_90_days": 480,
            **{column: 1 for column in FEATURE_COLUMNS},
        }

        example = _training_examples_from_rows([row])[0]

        self.assertEqual(41, example["customer_number"])
        self.assertFalse(example["label"])
        self.assertEqual([1.0] * len(FEATURE_COLUMNS), example["features"])
        self.assertNotIn(
            "average_call_duration_minutes_last_90_days",
            FEATURE_COLUMNS,
        )

    def test_prediction_outcome_rows_use_the_observed_90_day_label(self):
        row = {
            "snapshot_time": datetime(2026, 9, 15, tzinfo=timezone.utc),
            "customer_number": 41,
            "outcome_at_risk_90d": False,
            **{column: 1 for column in FEATURE_COLUMNS},
        }

        example = _prediction_outcome_examples_from_rows([row])[0]

        self.assertEqual(row["snapshot_time"], example["cutoff_date"])
        self.assertEqual(41, example["customer_number"])
        self.assertFalse(example["label"])
        self.assertEqual([1.0] * len(FEATURE_COLUMNS), example["features"])

    def test_manual_review_weight_is_weaker_than_observed_outcome_weight(self):
        self.assertGreater(MANUAL_FEEDBACK_SAMPLE_WEIGHT, 0)
        self.assertLess(MANUAL_FEEDBACK_SAMPLE_WEIGHT, PREDICTION_OUTCOME_SAMPLE_WEIGHT)

    def test_fit_training_model_routes_sample_weights_to_logistic_regression(self):
        model = RecordingModel()
        example = {"features": [1.0], "label": False}

        _fit_training_model(model, [example], [MANUAL_FEEDBACK_SAMPLE_WEIGHT])

        self.assertEqual([example["features"]], model.features)
        self.assertEqual([example["label"]], model.labels)
        self.assertEqual(
            {"logisticregression__sample_weight": [MANUAL_FEEDBACK_SAMPLE_WEIGHT]},
            model.parameters,
        )

    def test_model_explanation_factors_show_risk_direction_and_actual_values(self):
        features = [0.0] * len(FEATURE_COLUMNS)
        standardized_features = [0.0] * len(FEATURE_COLUMNS)
        coefficients = [0.0] * len(FEATURE_COLUMNS)
        days_since_invoice = FEATURE_COLUMNS.index("days_since_last_invoice")
        recent_invoice_count = FEATURE_COLUMNS.index("invoice_count_last_90_days")
        features[days_since_invoice] = 218
        features[recent_invoice_count] = 0
        standardized_features[days_since_invoice] = 2
        standardized_features[recent_invoice_count] = -1
        coefficients[days_since_invoice] = 0.5
        coefficients[recent_invoice_count] = 0.8

        factors = _model_explanation_factors(
            features,
            standardized_features,
            coefficients,
        )

        self.assertEqual(
            {
                "feature": "Time since last invoice",
                "value": "218 days",
                "effect": "raises",
            },
            factors[0],
        )
        self.assertEqual(
            {
                "feature": "Invoices in the last 90 days",
                "value": "0",
                "effect": "lowers",
            },
            factors[1],
        )

    def test_model_calculation_breakdown_reconstructs_estimated_risk(self):
        features = [0.0] * len(FEATURE_COLUMNS)
        standardized_features = [0.0] * len(FEATURE_COLUMNS)
        coefficients = [0.0] * len(FEATURE_COLUMNS)
        days_since_invoice = FEATURE_COLUMNS.index("days_since_last_invoice")
        recent_invoice_count = FEATURE_COLUMNS.index("invoice_count_last_90_days")
        features[days_since_invoice] = 218
        standardized_features[days_since_invoice] = 2
        standardized_features[recent_invoice_count] = -1
        coefficients[days_since_invoice] = 0.5
        coefficients[recent_invoice_count] = 0.8

        breakdown = _model_calculation_breakdown(
            features,
            standardized_features,
            coefficients,
            0.25,
        )

        self.assertAlmostEqual(0.45, breakdown["linearScore"])
        self.assertAlmostEqual(
            1 / (1 + math.exp(-0.45)),
            breakdown["estimatedRisk"],
        )
        self.assertEqual(len(FEATURE_COLUMNS), len(breakdown["factors"]))
        self.assertEqual(
            "218 days",
            breakdown["factors"][days_since_invoice]["actualValue"],
        )
        self.assertAlmostEqual(
            1.0,
            breakdown["factors"][days_since_invoice]["contribution"],
        )

    def test_ai_explanations_include_top_ten_and_all_accounts_at_or_above_99_percent(self):
        recommendations = [
            {"rank": 1, "estimatedRisk": 0.1},
            {"rank": 10, "estimatedRisk": 0.2},
            {"rank": 11, "estimatedRisk": 0.9899},
            {"rank": 12, "estimatedRisk": 0.99},
            {"rank": 13, "estimatedRisk": 0.999},
        ]

        selected = _customers_requiring_explanations(recommendations)

        self.assertEqual([1, 10, 12, 13], [customer["rank"] for customer in selected])

    def test_ai_explanations_are_attached_to_the_matching_rank(self):
        customers = [{"rank": 1}, {"rank": 2}]
        response = json.dumps(
            {
                "accounts": [
                    {"rank": 2, "explanation": "Second account explanation."},
                    {"rank": 1, "explanation": "First account explanation."},
                ]
            }
        )

        _apply_generated_explanations(customers, response)

        self.assertEqual("First account explanation.", customers[0]["aiExplanation"])
        self.assertEqual("Second account explanation.", customers[1]["aiExplanation"])

    def test_ai_explanations_reject_a_missing_rank(self):
        customers = [{"rank": 1}, {"rank": 2}]

        with self.assertRaisesRegex(ValueError, "every selected account"):
            _apply_generated_explanations(
                customers,
                json.dumps({"accounts": [{"rank": 1, "explanation": "Only one."}]}),
            )

    def test_ai_explanations_reject_duplicate_ranks(self):
        customers = [{"rank": 1}, {"rank": 2}]

        with self.assertRaisesRegex(ValueError, "invalid or duplicate"):
            _apply_generated_explanations(
                customers,
                json.dumps(
                    {
                        "accounts": [
                            {"rank": 1, "explanation": "First response."},
                            {"rank": 1, "explanation": "Duplicate response."},
                        ]
                    }
                ),
            )

    @unittest.skipUnless(
        importlib.util.find_spec("sklearn"),
        "Install RetentionTraining/requirements.txt to test logistic regression.",
    )
    def test_logistic_model_fits_labeled_examples_and_returns_probabilities(self):
        examples = []
        months = [(2025, 11), (2025, 12)] + [
            (2026, month) for month in range(1, 10)
        ]
        for month_index, (year, month) in enumerate(months):
            for number in range(1, 11):
                customer = self.customer(
                    number,
                    current_count=max(0, 10 - number + month_index % 3),
                    prior_count=10,
                )
                examples.append(
                    {
                        "cutoff_date": datetime(
                            year,
                            month,
                            1,
                            tzinfo=timezone.utc,
                        ),
                        "customer_number": number,
                        "features": customer["features"],
                        "label": (number + month_index) % 2 == 0,
                    }
                )

        split = partition_training_examples(examples)
        model = make_model()
        sample_weights = [1.0] * len(split["training"])
        sample_weights[-1] = MANUAL_FEEDBACK_SAMPLE_WEIGHT
        _fit_training_model(
            model,
            split["training"],
            sample_weights,
        )
        fold = evaluate_holdout(model, split["training"], split["holdout"], split)

        self.assertEqual(70, fold["trainingExamples"])
        self.assertEqual(20, fold["testExamples"])
        self.assertIsNotNone(fold["rocAuc"])
        self.assertIsNotNone(fold["averagePrecision"])
        self.assertTrue(0 <= fold["precisionAtTop10Percent"] <= 1)

    @staticmethod
    def customer(
        number,
        current_count,
        prior_count,
        current_amount=None,
        prior_amount=None,
        current_calls=1,
        prior_calls=1,
    ):
        values = {
            "comparison_window_days": 90,
            "invoice_count_last_90_days": current_count,
            "invoice_count_same_period_last_year": prior_count,
            "invoice_amount_last_90_days": (
                current_count * 100 if current_amount is None else current_amount
            ),
            "invoice_amount_same_period_last_year": (
                prior_count * 100 if prior_amount is None else prior_amount
            ),
            "days_since_last_invoice": number,
            "completed_call_count_last_90_days": current_calls,
            "completed_call_count_same_period_last_year": prior_calls,
            "other_closed_call_count_last_90_days": 0,
            "other_closed_call_count_same_period_last_year": 0,
        }
        return {
            "customer_number": number,
            "customer_name": f"Customer {number}",
            "features": [values[column] for column in FEATURE_COLUMNS],
        }


if __name__ == "__main__":
    unittest.main()
