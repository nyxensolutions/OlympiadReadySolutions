"use client";

import { useEffect, useRef, useState } from "react";
import { Crown, Sparkles, CheckCircle, ArrowRight, Zap, Loader2 } from "lucide-react";
import type {
  AttemptResult,
  GeneratedPaper,
  PreviewRequest,
  QuotaError,
  Subject
} from "@/lib/types";
import { recommendNextDifficulty, SUBJECTS, SUBJECT_GRADE_MAP, isSubjectAvailable } from "@/lib/types";
import { useSubscription } from "@/lib/useSubscription";
import { useAuth } from "@clerk/nextjs";
import { ConfigForm } from "./ConfigForm";
import { TestArena } from "./TestArena";
import { ResultsScreen } from "./ResultsScreen";
import { SubscriptionBadge } from "./SubscriptionBadge";
import { UpgradeModal } from "./UpgradeModal";

const API_URL = process.env.NEXT_PUBLIC_API_URL || "http://localhost:5080";

type Phase =
  | { kind: "config"; suggestedConfig?: Partial<PreviewRequest>; adaptiveMessage?: string }
  | { kind: "arena"; config: PreviewRequest; paper: GeneratedPaper; simulationMode: boolean }
  | { kind: "results"; result: AttemptResult; simulationMode: boolean };

export function GeneratorFlow({ initialConfig, autoStart, olympiadId }: { initialConfig?: Partial<PreviewRequest>, autoStart?: boolean, olympiadId?: string } = {}) {
  const [phase, setPhase] = useState<Phase>({ kind: "config", suggestedConfig: initialConfig });
  const [showUpgrade, setShowUpgrade] = useState(false);
  const [upgradeReason, setUpgradeReason] = useState<string | undefined>(undefined);
  const { status, refresh } = useSubscription();
  const { getToken } = useAuth();

  const [upgradeGrade, setUpgradeGrade] = useState<number | undefined>(undefined);
  const [upgradeSubject, setUpgradeSubject] = useState<string | undefined>(undefined);
  const softNudgeTimer = useRef<ReturnType<typeof setTimeout> | null>(null);

  // Quick Test state
  const [quickTestOpen, setQuickTestOpen] = useState(false);
  const [qtGrade, setQtGrade] = useState<number>(initialConfig?.grade || 5);
  const [qtSubject, setQtSubject] = useState<Subject>(
    (initialConfig?.subject as Subject) || "Mathematics"
  );
  const [qtLoading, setQtLoading] = useState(false);
  const [qtError, setQtError] = useState<string | null>(null);

  const qtAvailableSubjects = SUBJECTS.filter((s) => isSubjectAvailable(s, qtGrade));

  async function handleQuickTest() {
    setQtLoading(true);
    setQtError(null);
    try {
      const token = await getToken();
      const res = await fetch(`${API_URL}/api/generate/quick-test`, {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          ...(token ? { Authorization: `Bearer ${token}` } : {})
        },
        body: JSON.stringify({ subject: qtSubject, grade: qtGrade, difficulty: "Foundation", count: 5 })
      });
      const data = await res.json();
      if (!res.ok) {
        if (data.code === "QUICK_TEST_LIMIT") {
          openUpgrade(`You've used all 5 free Quick Tests. Subscribe to any subject to keep practising.`, qtGrade, qtSubject);
          return;
        }
        throw new Error(data.message || `Quick Test failed (${res.status})`);
      }
      const paper: GeneratedPaper = {
        paperId: "",
        title: `Quick Test · ${qtSubject} · Class ${qtGrade}`,
        subject: qtSubject,
        grade: qtGrade,
        difficulty: "Foundation",
        questions: data.questions,
        explanationsLocked: true
      };
      setQuickTestOpen(false);
      setPhase({ kind: "arena", config: { subject: qtSubject, grade: qtGrade, difficulty: "Foundation", count: 5 }, paper, simulationMode: false });
      void refresh();
    } catch (err) {
      setQtError(err instanceof Error ? err.message : "Failed to start Quick Test");
    } finally {
      setQtLoading(false);
    }
  }

  // Soft upgrade nudge: when the user completes their second-to-last free paper (1 left),
  // show the upgrade modal 2.5s into the results screen — fires exactly once.
  useEffect(() => {
    if (
      phase.kind === "results" &&
      status?.tier === "Free" &&
      typeof status.used === "number" &&
      status.used === (status.limit ?? 1) - 1
    ) {
      softNudgeTimer.current = setTimeout(() => {
        openUpgrade(`You've completed ${status.used} of ${status.limit ?? 1} free papers — unlock unlimited practice for ₹129/subject/month.`);
      }, 2500);
    }
    return () => {
      if (softNudgeTimer.current) clearTimeout(softNudgeTimer.current);
    };
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [phase.kind]);

  function openUpgrade(reason?: string, grade?: number, subject?: string) {
    setUpgradeReason(reason);
    setUpgradeGrade(grade);
    setUpgradeSubject(subject);
    setShowUpgrade(true);
  }

  function handleQuotaExceeded(info: QuotaError, grade: number, subject: string) {
    openUpgrade(info.message, grade, subject);
  }

  function handleRestart(result: AttemptResult) {
    const score = result.questions.reduce(
      (acc, q, i) => acc + (result.userAnswers[i] === q.answer ? 1 : 0),
      0
    );
    const pct = result.questions.length > 0 ? (score / result.questions.length) * 100 : 0;
    const rec = recommendNextDifficulty(pct, result.config.difficulty);
    setPhase({
      kind: "config",
      suggestedConfig: rec ? { ...result.config, difficulty: rec.difficulty } : result.config,
      adaptiveMessage: rec?.reason,
    });
  }

  return (
    <div className="w-full max-w-6xl">
      {phase.kind === "config" && (
        <div className="mb-4 flex flex-wrap items-center justify-between gap-2">
          <SubscriptionBadge status={status} />
          <div className="flex items-center gap-2">
            {/* Quick Test button — visible for free users who have tests left */}
            {status?.tier === "Free" && (status?.quickTestsLeft ?? 5) > 0 && (
              <button
                type="button"
                onClick={() => setQuickTestOpen((v) => !v)}
                className="inline-flex items-center gap-1.5 rounded-full bg-brand-50 px-3 py-1 text-xs font-semibold text-brand-700 ring-1 ring-brand-600/20 hover:bg-brand-100"
              >
                <Zap className="h-3 w-3" />
                Quick Test ({status?.quickTestsLeft ?? 5} left)
              </button>
            )}
            {status?.tier !== "Pro" && status?.tier !== "School" && (
              <button
                type="button"
                onClick={() => openUpgrade()}
                className="inline-flex items-center gap-1.5 rounded-full bg-achiever-50 px-3 py-1 text-xs font-semibold text-achiever-700 ring-1 ring-achiever-600/20 hover:bg-achiever-100"
              >
                <Crown className="h-3 w-3" />
                {status?.tier === "Modular" ? "Unlock More Subjects" : "Upgrade to Pro"}
              </button>
            )}
          </div>
        </div>
      )}

      {/* Quick Test Panel */}
      {phase.kind === "config" && quickTestOpen && (
        <div className="mb-4 rounded-xl border border-brand-200 bg-brand-50 p-4">
          <div className="flex items-center justify-between mb-3">
            <div className="flex items-center gap-2">
              <Zap className="h-4 w-4 text-brand-600" />
              <span className="text-sm font-semibold text-brand-900">Quick Test · 5 questions</span>
              {typeof status?.quickTestsLeft === "number" && (
                <span className="text-xs font-medium text-brand-600 bg-brand-100 px-2 py-0.5 rounded-full">
                  {status.quickTestsLeft} of 5 left
                </span>
              )}
            </div>
            <button type="button" onClick={() => { setQuickTestOpen(false); setQtError(null); }} className="text-xs text-slate-400 hover:text-slate-600">Close</button>
          </div>
          <div className="flex flex-wrap items-end gap-3">
            <div>
              <label className="block text-xs font-medium text-slate-600 mb-1">Class</label>
              <select
                value={qtGrade}
                onChange={(e) => {
                  const g = Number(e.target.value);
                  setQtGrade(g);
                  if (!isSubjectAvailable(qtSubject, g)) setQtSubject("Mathematics");
                }}
                className="rounded-lg border border-slate-300 bg-white px-2 py-1.5 text-sm focus:border-brand-500 focus:outline-none"
              >
                {Array.from({ length: 12 }).map((_, i) => (
                  <option key={i + 1} value={i + 1}>Class {i + 1}</option>
                ))}
              </select>
            </div>
            <div>
              <label className="block text-xs font-medium text-slate-600 mb-1">Subject</label>
              <select
                value={qtSubject}
                onChange={(e) => setQtSubject(e.target.value as Subject)}
                className="rounded-lg border border-slate-300 bg-white px-2 py-1.5 text-sm focus:border-brand-500 focus:outline-none"
              >
                {qtAvailableSubjects.map((s) => (
                  <option key={s} value={s}>{s}</option>
                ))}
              </select>
            </div>
            <button
              type="button"
              onClick={handleQuickTest}
              disabled={qtLoading}
              className="inline-flex items-center gap-1.5 rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white transition hover:bg-brand-700 disabled:bg-slate-400"
            >
              {qtLoading ? <><Loader2 className="h-4 w-4 animate-spin" /> Loading…</> : <><Zap className="h-4 w-4" /> Start Quick Test</>}
            </button>
          </div>
          {qtError && <p className="mt-2 text-xs text-red-600">{qtError}</p>}
          <p className="mt-2 text-xs text-slate-500">Explanations are locked — subscribe to unlock full explanations.</p>
        </div>
      )}

      <div className="flex justify-center">
        {phase.kind === "config" && status?.tier === "Free" && typeof status.used === "number" && status.used >= (status.limit ?? 1) ? (
          <div className="w-full max-w-lg rounded-2xl border border-achiever-200 bg-gradient-to-b from-achiever-50 to-white p-8 shadow-sm text-center">
            <div className="mb-4 inline-flex items-center justify-center w-14 h-14 rounded-full bg-achiever-100">
              <Sparkles className="h-7 w-7 text-achiever-600" />
            </div>
            <h2 className="text-xl font-bold text-gray-900 mb-1">
              You&apos;ve used your free paper
            </h2>
            <p className="text-sm text-gray-500 mb-6">
              Unlock unlimited AI-generated practice papers for any subject and grade.
            </p>
            <ul className="text-left space-y-2 mb-7">
              {[
                "Unlimited AI-generated papers per subject",
                "Olympiad, Standard & Speed difficulty levels",
                "Instant detailed explanations for every answer",
                "Track your progress over time",
              ].map((feat) => (
                <li key={feat} className="flex items-start gap-2 text-sm text-gray-700">
                  <CheckCircle className="h-4 w-4 text-achiever-500 mt-0.5 shrink-0" />
                  {feat}
                </li>
              ))}
            </ul>
            {/* Quick Test CTA for users who've used their free paper */}
            {typeof status?.quickTestsLeft === "number" && status.quickTestsLeft > 0 && (
              <div className="mb-5 rounded-lg border border-brand-100 bg-brand-50 p-3 text-left">
                <p className="text-xs font-semibold text-brand-700">Still have {status.quickTestsLeft} Quick Test{status.quickTestsLeft !== 1 ? "s" : ""} left!</p>
                <p className="mt-0.5 text-xs text-slate-500">Try a 5-question sampler for free.</p>
                <button
                  type="button"
                  onClick={() => setQuickTestOpen(true)}
                  className="mt-2 inline-flex items-center gap-1.5 rounded-lg bg-brand-600 px-3 py-1.5 text-xs font-semibold text-white hover:bg-brand-700"
                >
                  <Zap className="h-3.5 w-3.5" /> Take a Quick Test
                </button>
              </div>
            )}
            <div className="mb-3 text-xs text-gray-400 font-medium uppercase tracking-wide mt-2">Starting from</div>
            <div className="mb-1 flex items-baseline justify-center gap-2">
              <span className="text-3xl font-extrabold text-gray-900">₹49</span>
              <span className="text-sm text-gray-500">/ subject / week</span>
            </div>
            <p className="mb-5 text-xs text-gray-400 text-center">or ₹129 / subject / month</p>
            <button
              type="button"
              onClick={() => openUpgrade(`You've used your free paper. Upgrade to continue practising.`)}
              className="inline-flex w-full items-center justify-center gap-2 rounded-xl bg-achiever-600 px-6 py-3 text-sm font-semibold text-white shadow hover:bg-achiever-700 transition-colors"
            >
              Upgrade to Pro <ArrowRight className="h-4 w-4" />
            </button>
            <p className="mt-3 text-xs text-gray-400">
              Cancel anytime. No hidden fees.
            </p>
          </div>
        ) : phase.kind === "config" && (
          <ConfigForm
            initialConfig={phase.suggestedConfig}
            adaptiveMessage={phase.adaptiveMessage}
            autoStart={autoStart}
            olympiadId={olympiadId}
            onGenerated={(config, paper, simulationMode) => {
              setPhase({ kind: "arena", config, paper, simulationMode });
              void refresh();
            }}
            onQuotaExceeded={handleQuotaExceeded}
            onRequiresUpgrade={() => openUpgrade("Level 2 practice requires a Pro subscription.")}
            status={status}
          />
        )}
        {phase.kind === "arena" && (
          <TestArena
            config={phase.config}
            paper={phase.paper}
            simulationMode={phase.simulationMode}
            onSubmit={(result) => setPhase({ kind: "results", result, simulationMode: phase.simulationMode })}
          />
        )}
        {phase.kind === "results" && (
          <ResultsScreen
            result={phase.result}
            simulationMode={phase.simulationMode}
            onRestart={() => handleRestart(phase.result)}
            onUpgradeClick={() => openUpgrade("Subscribe to unlock step-by-step explanations for every question.")}
          />
        )}
      </div>

      <UpgradeModal
        open={showUpgrade}
        onClose={() => setShowUpgrade(false)}
        onUpgraded={() => void refresh()}
        reason={upgradeReason}
        initialGrade={upgradeGrade}
        initialSubject={upgradeSubject}
      />
    </div>
  );
}
