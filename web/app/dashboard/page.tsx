"use client";

import Link from "next/link";
import Image from "next/image";
import { useEffect, useState } from "react";
import { BarChart2, BookOpen, Crown, FileText, Flame, Link2, Lock, Loader2, Shield, Sparkles, TrendingUp, Trophy, Award, School as SchoolIcon, CheckCircle2 } from "lucide-react";
import { useAuth } from "@clerk/nextjs";
import { AppHeader } from "@/components/AppHeader";
import { AuthGate } from "@/components/AuthGate";
import { DailyQuizCard } from "@/components/DailyQuizCard";
import { LeaderboardSection } from "@/components/LeaderboardCard";
import { MasteryHeatmap } from "@/components/MasteryHeatmap";
import { RecentPapersCard } from "@/components/RecentPapersCard";
import { ScoreTrendChart } from "@/components/ScoreTrendChart";
import { SubscriptionBadge } from "@/components/SubscriptionBadge";
import { BillingHistoryCard } from "@/components/BillingHistoryCard";
import { UpgradeModal } from "@/components/UpgradeModal";
import { OnboardingModal } from "@/components/OnboardingModal";
import { CertificateModal, type CertificateConfig } from "@/components/CertificateModal";
import type { DashboardSummary } from "@/lib/types";
import { getShieldState, useShield as consumeShield } from "@/lib/streakShield";

const API_URL = process.env.NEXT_PUBLIC_API_URL || "http://localhost:5080";

function computeStreak(
  results: DashboardSummary["results"],
  shieldedDates: string[] = []
): number {
  if (results.length === 0 && shieldedDates.length === 0) return 0;
  const practicedDates = new Set(results.map((r) => r.completedAt.split("T")[0]));
  shieldedDates.forEach((d) => practicedDates.add(d));
  const dates = [...practicedDates].sort().reverse();
  if (dates.length === 0) return 0;
  const today = new Date().toISOString().split("T")[0];
  const yesterday = new Date(Date.now() - 86_400_000).toISOString().split("T")[0];
  if (dates[0] !== today && dates[0] !== yesterday) return 0;
  let streak = 1;
  for (let i = 1; i < dates.length; i++) {
    const diff =
      (new Date(dates[i - 1]).getTime() - new Date(dates[i]).getTime()) / 86_400_000;
    if (diff === 1) streak++;
    else break;
  }
  return streak;
}

type Badge = {
  id: string;
  emoji: string;
  label: string;
  description: string;
  earned: boolean;
};

function computeBadges(data: DashboardSummary): Badge[] {
  const { results } = data;
  const streak = computeStreak(results);
  const totalTests = results.length;

  const bestPct =
    totalTests === 0
      ? 0
      : Math.max(
          ...results.map((r) =>
            r.totalQuestions > 0 ? (r.score / r.totalQuestions) * 100 : 0
          )
        );

  // Distinct subjects practiced
  const subjectSet = new Set(results.map((r) => r.subject).filter(Boolean));

  // Subjects where student scored 90%+ at least once
  const masteredSubjects = new Set(
    results
      .filter((r) => r.totalQuestions > 0 && (r.score / r.totalQuestions) * 100 >= 90)
      .map((r) => r.subject)
  );

  // Consecutive 90%+ tests (for "On Fire" badge)
  let maxConsecutiveHigh = 0;
  let curConsecutive = 0;
  for (const r of [...results].reverse()) {
    const pct = r.totalQuestions > 0 ? (r.score / r.totalQuestions) * 100 : 0;
    if (pct >= 90) { curConsecutive++; maxConsecutiveHigh = Math.max(maxConsecutiveHigh, curConsecutive); }
    else curConsecutive = 0;
  }

  // Score improvement (Comeback King): any retake where score improved by 20+ pct points
  const byPaper: Record<string, number[]> = {};
  for (const r of results) {
    const key = r.paperTitle ?? "";
    if (!byPaper[key]) byPaper[key] = [];
    byPaper[key].push(r.totalQuestions > 0 ? (r.score / r.totalQuestions) * 100 : 0);
  }
  const hasComeback = Object.values(byPaper).some((scores) => {
    if (scores.length < 2) return false;
    for (let i = 1; i < scores.length; i++) {
      if (scores[i] - scores[i - 1] >= 20) return true;
    }
    return false;
  });

  return [
    // ── Activity ──────────────────────────────────────────────────
    {
      id: "first_test",
      emoji: "🚀",
      label: "First Step",
      description: "Complete your first practice test",
      earned: totalTests >= 1,
    },
    {
      id: "five_tests",
      emoji: "🔁",
      label: "On a Roll",
      description: "Complete 5 practice tests",
      earned: totalTests >= 5,
    },
    {
      id: "ten_tests",
      emoji: "💪",
      label: "Dedicated",
      description: "Complete 10 practice tests",
      earned: totalTests >= 10,
    },
    {
      id: "twenty_five_tests",
      emoji: "🎓",
      label: "Knowledge Seeker",
      description: "Complete 25 practice tests",
      earned: totalTests >= 25,
    },
    {
      id: "century",
      emoji: "💯",
      label: "Century",
      description: "Complete 100 practice tests",
      earned: totalTests >= 100,
    },
    // ── Accuracy ──────────────────────────────────────────────────
    {
      id: "sharpshooter",
      emoji: "🎯",
      label: "Sharpshooter",
      description: "Score 90% or above in any test",
      earned: bestPct >= 90,
    },
    {
      id: "perfect",
      emoji: "⭐",
      label: "Perfect Score",
      description: "Get every question right in a test",
      earned: results.some((r) => r.score === r.totalQuestions && r.totalQuestions > 0),
    },
    {
      id: "on_fire",
      emoji: "🔴",
      label: "On Fire",
      description: "Score 90%+ in 5 tests in a row",
      earned: maxConsecutiveHigh >= 5,
    },
    {
      id: "comeback",
      emoji: "📈",
      label: "Comeback King",
      description: "Improve your score by 20+ points on a retake",
      earned: hasComeback,
    },
    // ── Streaks ───────────────────────────────────────────────────
    {
      id: "streak_3",
      emoji: "🔥",
      label: "3-Day Streak",
      description: "Practice 3 days in a row",
      earned: streak >= 3,
    },
    {
      id: "streak_7",
      emoji: "🏅",
      label: "Week Warrior",
      description: "Practice every day for a week",
      earned: streak >= 7,
    },
    {
      id: "streak_30",
      emoji: "🗓️",
      label: "Iron Will",
      description: "Practice every day for 30 days",
      earned: streak >= 30,
    },
    // ── Speed ─────────────────────────────────────────────────────
    {
      id: "speed",
      emoji: "⚡",
      label: "Speed Demon",
      description: "Finish a 10-question test in under 5 minutes",
      earned: results.some((r) => r.totalQuestions >= 10 && r.timeTakenSeconds < 300),
    },
    {
      id: "lightning",
      emoji: "🌩️",
      label: "Lightning",
      description: "Finish a 20-question test in under 8 minutes",
      earned: results.some((r) => r.totalQuestions >= 20 && r.timeTakenSeconds < 480),
    },
    // ── Breadth ───────────────────────────────────────────────────
    {
      id: "explorer",
      emoji: "🌍",
      label: "Explorer",
      description: "Practice tests in 3 different subjects",
      earned: subjectSet.size >= 3,
    },
    {
      id: "all_rounder",
      emoji: "🌟",
      label: "All-Rounder",
      description: "Score 90%+ in 3 different subjects",
      earned: masteredSubjects.size >= 3,
    },
    // ── Milestones ────────────────────────────────────────────────
    {
      id: "mock_3",
      emoji: "🏆",
      label: "Mock Master",
      description: "Complete 3 Full Mock Exams",
      earned: results.filter((r) => r.paperTitle?.startsWith("Mock Exam")).length >= 3,
    },
    {
      id: "mock_10",
      emoji: "🎖️",
      label: "Mock Veteran",
      description: "Complete 10 Full Mock Exams",
      earned: results.filter((r) => r.paperTitle?.startsWith("Mock Exam")).length >= 10,
    },
    {
      id: "mock_25",
      emoji: "👑",
      label: "Mock Champion",
      description: "Complete 25 Full Mock Exams",
      earned: results.filter((r) => r.paperTitle?.startsWith("Mock Exam")).length >= 25,
    },
    {
      id: "flawless_mock",
      emoji: "💎",
      label: "Flawless Mock",
      description: "Score 100% on a Full Mock Exam",
      earned: results.some((r) => r.paperTitle?.startsWith("Mock Exam") && r.score === r.totalQuestions && r.totalQuestions > 0),
    },
    {
      id: "weekend_warrior",
      emoji: "⚔️",
      label: "Weekend Warrior",
      description: "Complete a practice test on the weekend",
      earned: results.some((r) => {
        const d = new Date(r.completedAt).getDay();
        return d === 0 || d === 6;
      }),
    },
    {
      id: "bug_hunter",
      emoji: "🕵️‍♂️",
      label: "Quality Assurance",
      description: "Report 10 valid questions to improve the platform",
      earned: (data as any).reportedCount >= 10,
    },
    {
      id: "bug_exterminator",
      emoji: "🛡️",
      label: "Bug Exterminator",
      description: "Report 50 valid questions to improve the platform",
      earned: (data as any).reportedCount >= 50,
    },
  ];
}

function getHierarchyTitle(earnedCount: number, totalCount: number) {
  if (totalCount > 0 && earnedCount === totalCount) return { label: "Olympiad Legend", emoji: "👑" };
  if (earnedCount >= 14) return { label: "Champion Scholar", emoji: "🏆" };
  if (earnedCount >= 10) return { label: "Olympiad Contender", emoji: "🏅" };
  if (earnedCount >= 6) return { label: "Knowledge Seeker", emoji: "🎓" };
  if (earnedCount >= 3) return { label: "Rising Star", emoji: "⭐" };
  if (earnedCount >= 1) return { label: "Rookie Scholar", emoji: "🔰" };
  return null;
}

export default function DashboardPage() {
  const [showOnboarding, setShowOnboarding] = useState(false);
  const { getToken } = useAuth();

  useEffect(() => {
    if (typeof window !== "undefined") {
      if (!localStorage.getItem("hasCompletedOnboarding")) {
        setShowOnboarding(true);
      }
    }
  }, []);

  const handleOnboardingComplete = async (data: import("@/components/OnboardingModal").OnboardingData) => {
    localStorage.setItem("hasCompletedOnboarding", "true");
    localStorage.setItem("onboardingGrade", String(data.grade));
    localStorage.setItem("onboardingSubject", data.subject);
    setShowOnboarding(false);

    if (data.schoolInviteCode) {
      try {
        const token = await getToken();
        const res = await fetch(`${API_URL}/api/schools/join`, {
          method: "POST",
          headers: { "Content-Type": "application/json", Authorization: `Bearer ${token}` },
          body: JSON.stringify({ inviteCode: data.schoolInviteCode }),
        });
        if (res.ok) {
          const school = await res.json();
          localStorage.setItem("schoolInfo", JSON.stringify({ name: school.name, logoUrl: school.logoUrl }));
        }
      } catch {
        // Non-fatal — user is still onboarded
      }
    }
  };

  return (
    <div className="min-h-screen bg-slate-50">
      <AppHeader active="dashboard" />
      <AuthGate>
        {showOnboarding && (
          <OnboardingModal onComplete={handleOnboardingComplete} />
        )}
        <DashboardBody />
      </AuthGate>
    </div>
  );
}

function DashboardBody() {
  const { getToken, isLoaded } = useAuth();
  const [data, setData] = useState<DashboardSummary | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [shareToken, setShareToken] = useState<string | null>(null);
  const [shareCopied, setShareCopied] = useState(false);
  const [showUpgrade, setShowUpgrade] = useState(false);
  const [certConfig, setCertConfig] = useState<CertificateConfig | null>(null);
  const [shieldState, setShieldState] = useState<{ shields: number; usedDates: string[] }>({
    shields: 0,
    usedDates: [],
  });

  useEffect(() => {
    if (!isLoaded) return;
    let cancelled = false;
    (async () => {
      setLoading(true);
      setError(null);
      try {
        const token = await getToken();
        const res = await fetch(`${API_URL}/api/dashboard/summary`, {
          headers: token ? { Authorization: `Bearer ${token}` } : {}
        });
        if (!res.ok) throw new Error(`Failed to load dashboard (${res.status})`);
        const summary: DashboardSummary = await res.json();
        if (!cancelled) {
          setData(summary);
          // Keep AppHeader's school logo in sync with fresh API data
          if (summary.subscription.school) {
            localStorage.setItem("schoolInfo", JSON.stringify({
              name: summary.subscription.school.name,
              logoUrl: summary.subscription.school.logoUrl,
            }));
          } else {
            localStorage.removeItem("schoolInfo");
          }
          const tier = summary.subscription.tier as "Free" | "Pro";
          const ss = getShieldState(tier);
          setShieldState({ shields: ss.shields, usedDates: ss.usedDates });
        }
      } catch (err) {
        if (!cancelled) setError(err instanceof Error ? err.message : "Failed to load");
      } finally {
        if (!cancelled) setLoading(false);
      }
    })();
    return () => { cancelled = true; };
  }, [getToken, isLoaded]);

  // Scroll to hash anchor after async data loads (browser fires hash scroll before content renders)
  useEffect(() => {
    if (!data) return;
    const hash = window.location.hash;
    if (!hash) return;
    const el = document.getElementById(hash.slice(1));
    if (el) el.scrollIntoView({ behavior: "smooth" });
  }, [data]);

  if (loading) {
    return (
      <div className="flex items-center justify-center gap-2 py-40 text-sm text-slate-500">
        <Loader2 className="h-4 w-4 animate-spin" />
        Loading your dashboard…
      </div>
    );
  }

  if (error) {
    return (
      <div className="mx-auto max-w-6xl px-4 py-10">
        <div className="rounded-lg border border-red-200 bg-red-50 p-4 text-sm text-red-800">
          {error}
        </div>
      </div>
    );
  }

  if (!data) return null;

  const streak = computeStreak(data.results, shieldState.usedDates);
  const badges = computeBadges(data);
  const earnedCount = badges.filter((b) => b.earned).length;
  const currentTitle = getHierarchyTitle(earnedCount, badges.length);

  // Grade + subject for daily quiz: most recent paper, then onboarding prefs, then defaults
  const onboardingGrade = typeof window !== "undefined" ? Number(localStorage.getItem("onboardingGrade") || 0) : 0;
  const onboardingSubject = typeof window !== "undefined" ? localStorage.getItem("onboardingSubject") || "" : "";
  const preferredGrade = data.papers[0]?.grade ?? (onboardingGrade || 6);
  const preferredSubject = data.papers[0]?.subject ?? (onboardingSubject || "Mathematics");

  const avg =
    data.results.length === 0
      ? 0
      : Math.round(
          data.results.reduce(
            (a, r) => a + (r.totalQuestions === 0 ? 0 : (r.score * 100) / r.totalQuestions),
            0
          ) / data.results.length
        );

  const mockExams = data.results.filter(r => r.paperTitle?.startsWith("Mock Exam"));

  function openCertificate(badge: Badge) {
    const isLegend = earnedCount === badges.length;
    setCertConfig({
      badgeId: badge.id,
      badgeLabel: badge.label,
      badgeEmoji: badge.emoji,
      description: badge.description,
      rewardType: isLegend ? "physical" : "digital",
    });
  }

  return (
    <>
      {certConfig && (
        <CertificateModal
          config={certConfig}
          onClose={() => setCertConfig(null)}
        />
      )}
      {/* Gradient page banner */}
      <div className="bg-gradient-hero px-4 py-10 text-white shadow-md">
        <div className="mx-auto max-w-6xl flex flex-wrap items-center justify-between gap-4">
          <div>
            <p className="text-xs font-semibold uppercase tracking-widest text-brand-200">
              Dashboard
            </p>
            <h1 className="mt-1 text-2xl font-extrabold sm:text-3xl">
              Your progress at a glance
            </h1>
            <p className="mt-2 max-w-xl text-sm text-brand-200">
              Track scores, spot weak topics, and keep your streak alive.
            </p>
          </div>
          <div className="flex flex-wrap items-center gap-3">
            <SubscriptionBadge
              status={{
                tier: data.subscription.tier,
                used: data.subscription.used,
                limit: data.subscription.limit,
                allowed: data.subscription.allowed,
                onSchoolPilot: data.subscription.onSchoolPilot,
                school: data.subscription.school,
                activeUnlocks: data.subscription.activeUnlocks,
              }}
            />
            <button
              type="button"
              onClick={async () => {
                if (shareToken) {
                  const url = `${window.location.origin}/parent/${shareToken}`;
                  await navigator.clipboard.writeText(url);
                  setShareCopied(true);
                  setTimeout(() => setShareCopied(false), 2500);
                  return;
                }
                const token = await getToken();
                const res = await fetch(`${API_URL}/api/share/token`, {
                  headers: token ? { Authorization: `Bearer ${token}` } : {}
                });
                if (res.ok) {
                  const { token: t } = await res.json();
                  setShareToken(t);
                  const url = `${window.location.origin}/parent/${t}`;
                  await navigator.clipboard.writeText(url);
                  setShareCopied(true);
                  setTimeout(() => setShareCopied(false), 2500);
                }
              }}
              className="inline-flex items-center gap-1.5 rounded-xl border border-white/30 bg-white/10 px-3 py-2 text-sm font-semibold text-white backdrop-blur-sm transition hover:bg-white/20"
            >
              <Link2 className="h-4 w-4" />
              {shareCopied ? "Link copied!" : "Share with parent"}
            </button>
            <Link
              href="/"
              className="inline-flex items-center gap-1.5 rounded-xl bg-cta-600 px-4 py-2.5 text-sm font-bold text-white shadow-lg shadow-cta-600/30 transition-all hover:bg-cta-700 hover:scale-105"
            >
              <Sparkles className="h-4 w-4" />
              New paper
            </Link>
          </div>
        </div>
      </div>

      {/* Main content */}
      <div className="mx-auto max-w-6xl px-4 py-8 space-y-6">

        {/* August offer banner — shown to Free users who haven't started yet */}
        {data.subscription.tier === "Free" && !data.subscription.onSchoolPilot && data.subscription.used === 0 && (
          <div className="flex flex-wrap items-center gap-4 rounded-2xl border border-orange-200 bg-gradient-to-r from-orange-50 to-amber-50 px-5 py-4">
            <div className="text-2xl">🎉</div>
            <div className="flex-1 min-w-0">
              <p className="text-sm font-bold text-orange-900">Unlock unlimited practice papers</p>
              <p className="text-xs text-orange-700 mt-0.5">
                From ₹49/week · ₹129/subject/month · Champion (all subjects) ₹649/month · Cancel anytime.
              </p>
            </div>
            <button
              type="button"
              onClick={() => setShowUpgrade(true)}
              className="shrink-0 inline-flex items-center gap-1.5 rounded-xl bg-orange-500 px-4 py-2 text-xs font-bold text-white shadow transition hover:bg-orange-600"
            >
              <Crown className="h-3.5 w-3.5" />
              See offer
            </button>
          </div>
        )}

        {/* Free papers usage banner — shown to Free tier users only */}
        {data.subscription.tier === "Free" && !data.subscription.onSchoolPilot && (data.subscription.used > 0 || data.subscription.trialEnded) && (
          <div className={`flex flex-wrap items-center gap-4 rounded-2xl border px-5 py-4 ${
            (data.subscription.used >= data.subscription.limit || data.subscription.trialEnded)
              ? "border-red-200 bg-red-50"
              : data.subscription.used >= Math.floor(data.subscription.limit * 0.8)
              ? "border-amber-200 bg-amber-50"
              : "border-brand-200 bg-brand-50"
          }`}>
            <div className="flex-1 min-w-0">
              <p className={`text-sm font-bold ${
                (data.subscription.used >= data.subscription.limit || data.subscription.trialEnded) ? "text-red-800" : data.subscription.used >= Math.floor(data.subscription.limit * 0.8) ? "text-amber-800" : "text-brand-800"
              }`}>
                {data.subscription.trialEnded && data.subscription.used < data.subscription.limit
                  ? "Your free trial has ended 🎯"
                  : data.subscription.limit - data.subscription.used <= 0
                  ? "You've used all your free papers 🎯"
                  : `${data.subscription.used} of ${data.subscription.limit} free papers used`}
              </p>
              <p className={`text-xs mt-0.5 ${
                (data.subscription.used >= data.subscription.limit || data.subscription.trialEnded) ? "text-red-600" : data.subscription.used >= Math.floor(data.subscription.limit * 0.8) ? "text-amber-600" : "text-brand-600"
              }`}>
                {data.subscription.limit - data.subscription.used <= 0 || data.subscription.trialEnded
                  ? "Upgrade to continue practising with unlimited AI-generated papers."
                  : `${data.subscription.limit - data.subscription.used} paper${data.subscription.limit - data.subscription.used === 1 ? "" : "s"} remaining — unlock unlimited practice from ₹49/week.`}
              </p>
            </div>
            {/* Progress bar */}
            <div className="hidden sm:flex flex-col gap-1 w-36 shrink-0">
              <div className="h-2 w-full rounded-full bg-white/60">
                <div
                  className={`h-2 rounded-full transition-all ${
                    (data.subscription.used >= data.subscription.limit || data.subscription.trialEnded) ? "bg-red-500" : data.subscription.used >= Math.floor(data.subscription.limit * 0.8) ? "bg-amber-500" : "bg-brand-500"
                  }`}
                  style={{ width: `${Math.min(100, (data.subscription.used / data.subscription.limit) * 100)}%` }}
                />
              </div>
              <p className="text-xs text-slate-500 text-right">{Math.min(data.subscription.used, data.subscription.limit)}/{data.subscription.limit}</p>
            </div>
            <button
              type="button"
              onClick={() => setShowUpgrade(true)}
              className="shrink-0 inline-flex items-center gap-1.5 rounded-xl bg-brand-600 px-4 py-2 text-xs font-bold text-white shadow transition hover:bg-brand-700"
            >
              <Crown className="h-3.5 w-3.5" />
              Upgrade
            </button>
          </div>
        )}

        {/* Streak banner */}
        {streak >= 1 ? (
          <div className="flex flex-wrap items-center gap-3 rounded-2xl border border-orange-200 bg-orange-50 px-5 py-4">
            <Flame className="h-6 w-6 shrink-0 text-orange-500" />
            <div className="flex-1">
              <p className="text-sm font-bold text-orange-800">
                {streak}-day streak! Keep it up 🔥
              </p>
              <p className="text-xs text-orange-600">
                {streak >= 7
                  ? "You're on fire — a whole week of consistent practice!"
                  : "Practice again tomorrow to extend your streak."}
              </p>
            </div>
            {data.subscription.tier === "Pro" && shieldState.shields > 0 && (
              <div className="flex items-center gap-1.5 rounded-xl bg-indigo-100 px-3 py-1.5 text-xs font-semibold text-indigo-700">
                <Shield className="h-3.5 w-3.5" />
                {shieldState.shields} shield{shieldState.shields === 1 ? "" : "s"} left this month
              </div>
            )}
          </div>
        ) : (
          /* Streak broken — show shield option for Pro */
          <div className="flex flex-wrap items-center gap-3 rounded-2xl border border-white/40 bg-white/60 backdrop-blur-md px-5 py-4 shadow-md transition-all">
            <Flame className="h-6 w-6 shrink-0 text-slate-300" />
            <div className="flex-1">
              <p className="text-sm font-bold text-slate-700">No active streak</p>
              <p className="text-xs text-slate-500">
                {(data.subscription.tier === "Pro" || data.subscription.tier === "School") && shieldState.shields > 0
                  ? "Use a streak shield to protect yesterday's progress, or practise today to start a new streak."
                  : "Practise today to start building your streak!"}
              </p>
            </div>
            {(data.subscription.tier === "Pro" || data.subscription.tier === "School") && shieldState.shields > 0 && (
              <button
                type="button"
                onClick={() => {
                  const ok = consumeShield("Pro");
                  if (ok) {
                    const updated = getShieldState("Pro");
                    setShieldState({ shields: updated.shields, usedDates: updated.usedDates });
                  }
                }}
                className="inline-flex items-center gap-1.5 rounded-xl bg-brand-600 px-4 py-2 text-xs font-bold text-white shadow-sm transition hover:bg-brand-700"
              >
                <Shield className="h-3.5 w-3.5" />
                Use shield ({shieldState.shields} left)
              </button>
            )}
            {data.subscription.tier === "Free" && (
              <div className="rounded-xl border border-brand-200 bg-brand-50 px-3 py-2 text-xs text-brand-700">
                <span className="font-bold">Pro</span> users get 2 streak shields/month.
              </div>
            )}
          </div>
        )}

        {/* Mistake Bank Banner */}
        {data.mistakeCount > 0 && (
          <div className="flex flex-wrap items-center gap-4 rounded-2xl border border-red-200 bg-red-50/60 backdrop-blur-md px-5 py-4 shadow-md transition-all">
            <div className="inline-flex rounded-xl bg-gradient-to-br from-red-500 to-rose-600 p-2.5 text-white shadow-md">
              <BookOpen className="h-5 w-5" />
            </div>
            <div className="flex-1 min-w-[200px]">
              <p className="text-sm font-bold text-red-900">
                You have {data.mistakeCount} unresolved mistake{data.mistakeCount === 1 ? "" : "s"}
              </p>
              <p className="text-xs text-red-700 mt-0.5">
                Revise what you got wrong! Click below to generate a test focused entirely on fixing your mistakes.
              </p>
            </div>
            <Link
              href={`/?mistakes=true&subject=${data.mistakeSubject || data.results[0]?.subject || "Mathematics"}&grade=${data.mistakeGrade || preferredGrade}&count=50`}
              className="inline-flex items-center gap-1.5 rounded-xl bg-red-600 px-4 py-2.5 text-xs font-bold text-white shadow-lg shadow-red-600/30 transition hover:bg-red-700 hover:scale-105"
            >
              <Sparkles className="h-3.5 w-3.5" />
              Practice Mistakes
            </Link>
          </div>
        )}

        {/* Stat cards */}
        <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-4">
          <Stat label="Tests taken" value={String(data.results.length)} gradient="from-brand-600 to-accent-600" />
          <Stat
            label="Average score"
            value={data.results.length === 0 ? "—" : `${avg}%`}
            gradient="from-accent-600 to-brand-600"
          />
          <Stat
            label="Practice streak"
            value={streak === 0 ? "—" : `${streak} day${streak === 1 ? "" : "s"}`}
            sub={streak >= 1 ? "consecutive days" : "Start today!"}
            accent="text-orange-500"
            gradient="from-cta-600 to-amber-500"
          />
          <Stat
            label="Badges earned"
            value={`${earnedCount} / ${badges.length}`}
            sub="See below"
            gradient="from-amber-500 to-cta-600"
          />
        </div>

        {/* Daily quiz */}
        <DailyQuizCard grade={preferredGrade} subject={preferredSubject} />

        {/* Weekly report */}
        <WeeklyReport results={data.results} />

        {/* Achievements */}
        <div className="relative overflow-hidden rounded-2xl border border-amber-100 bg-gradient-to-br from-amber-50 via-white to-yellow-50 p-6 shadow-sm">
          {/* Trophy watermark */}
          <div className="pointer-events-none absolute -right-4 -top-4 h-28 w-28 opacity-10">
            <Image src="/kids-ui/decor/trophy.png" alt="" fill className="object-contain" />
          </div>
          {/* Confetti texture */}
          <div className="pointer-events-none absolute -left-2 bottom-0 h-full w-full opacity-[0.03]"
            style={{ backgroundImage: "url('/kids-ui/decor/confetti.png')", backgroundSize: 'cover' }} />
            <div className="mb-4 flex items-center justify-between">
              <div className="flex items-center gap-2">
                <div className="relative h-8 w-8">
                  <Image src="/kids-ui/decor/trophy.png" alt="Achievements" fill className="object-contain" />
                </div>
                <h2 className="text-lg font-semibold text-slate-900">Achievements</h2>
              </div>
              
              {currentTitle && (
                <button
                  onClick={() =>
                    setCertConfig({
                      badgeId: "title",
                      badgeLabel: currentTitle.label,
                      badgeEmoji: currentTitle.emoji,
                      description: `For achieving the prestigious title of ${currentTitle.label}`,
                      rewardType: "digital",
                    })
                  }
                  className="inline-flex items-center gap-1.5 rounded-xl bg-amber-500 px-4 py-2 text-xs font-bold text-white shadow-md shadow-amber-500/20 transition-all hover:scale-105 hover:bg-amber-600"
                >
                  🎓 Download Certificate
                </button>
              )}
            </div>

            <div className="mb-6 flex items-center gap-4 rounded-xl bg-indigo-50 p-4">
              <div className="flex h-12 w-12 items-center justify-center rounded-full bg-indigo-600 text-2xl shadow-md">
                {currentTitle?.emoji || "🔰"}
              </div>
              <div>
                <p className="text-sm font-bold text-indigo-900">{currentTitle?.label || "Newbie"}</p>
                <p className="text-xs text-indigo-700">Your current scholarly rank based on badges earned.</p>
              </div>
            </div>

          <div className="grid grid-cols-2 gap-3 sm:grid-cols-4 lg:grid-cols-5">
            {badges.map((badge) => (
              <div
                key={badge.id}
                title={badge.description}
                className={`relative flex flex-col items-center gap-1.5 rounded-xl border p-3 text-center transition ${
                  badge.earned
                    ? "border-amber-200 bg-gradient-to-b from-amber-50 to-white shadow-sm"
                    : "border-slate-200 bg-white"
                }`}
              >
                {!badge.earned && (
                  <span className="absolute right-2 top-2 rounded-full bg-slate-100 p-0.5">
                    <Lock className="h-3 w-3 text-slate-400" />
                  </span>
                )}
                <span className={`text-2xl ${badge.earned ? "" : "grayscale opacity-50"}`}>
                  {badge.emoji}
                </span>
                <p className={`text-xs font-bold ${badge.earned ? "text-amber-800" : "text-slate-500"}`}>
                  {badge.label}
                </p>
                <p className={`text-[10px] leading-tight ${badge.earned ? "text-amber-600" : "text-slate-400"}`}>
                  {badge.description}
                </p>
                {badge.earned ? (
                  <button
                    onClick={() => openCertificate(badge)}
                    className="mt-1 rounded-full bg-amber-500 hover:bg-amber-600 text-white px-2 py-0.5 text-[9px] font-bold uppercase tracking-wide transition"
                  >
                    🎓 Certificate
                  </button>
                ) : (
                  <span className="mt-0.5 rounded-full bg-slate-100 px-2 py-0.5 text-[9px] font-medium text-slate-400">
                    Locked
                  </span>
                )}
              </div>
            ))}
          </div>
        </div>

        {/* Mock Exams Summary */}
        {mockExams.length > 0 && (
          <section className="rounded-2xl border border-brand-200 bg-brand-50 p-6 shadow-lg transition-all hover:shadow-xl">
            <div className="flex items-center gap-3">
              <div className="inline-flex rounded-xl bg-gradient-to-br from-brand-500 to-indigo-600 p-2.5 text-white shadow-sm">
                <Trophy className="h-5 w-5" />
              </div>
              <div>
                <h2 className="text-lg font-semibold text-slate-900">Mock Exams Taken</h2>
                <p className="text-xs text-brand-700">Your full-length Olympiad simulations.</p>
              </div>
            </div>
            <div className="mt-4 grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
              {mockExams.map(m => {
                // If totalMarks is present, use it, else fallback to score
                const mScore = (m as any).totalMarks > 0 ? (m as any).earnedMarks : m.score;
                const mTotal = (m as any).totalMarks > 0 ? (m as any).totalMarks : m.totalQuestions;
                const mPct = Math.round((mScore / mTotal) * 100);
                
                return (
                  <div key={m.resultId} className="rounded-xl border border-brand-200 bg-white p-4 shadow-sm">
                    <p className="text-sm font-bold text-slate-800">{m.paperTitle}</p>
                    <p className="text-xs text-slate-500">{new Date(m.completedAt).toLocaleDateString()}</p>
                    <div className="mt-3 flex items-end justify-between">
                      <div>
                        <p className="text-2xl font-black text-brand-600">{mPct}%</p>
                        <p className="text-[10px] text-slate-500">{mScore} / {mTotal} Marks</p>
                      </div>
                      <span className="rounded-full bg-brand-100 px-2 py-0.5 text-[10px] font-bold text-brand-700">
                        {Math.floor(m.timeTakenSeconds / 60)}m {m.timeTakenSeconds % 60}s
                      </span>
                    </div>
                  </div>
                );
              })}
            </div>
            <div className="mt-4 text-center">
              <Link href="/mock-exams" className="text-sm font-bold text-brand-600 hover:text-brand-700">
                Take another Mock Exam →
              </Link>
            </div>
          </section>
        )}

        {/* Score trend */}
        <section className="rounded-2xl border border-white/40 bg-white/60 backdrop-blur-md p-6 shadow-lg transition-all hover:shadow-xl">
          <div className="flex items-center justify-between">
            <div className="flex items-center gap-3">
              <div className="inline-flex rounded-xl bg-gradient-to-br from-brand-600 to-accent-600 p-2.5 text-white shadow-sm">
                <TrendingUp className="h-5 w-5" />
              </div>
              <h2 className="text-lg font-semibold text-slate-900">Score trend</h2>
            </div>
            <span className="text-xs text-slate-500">
              Last {data.results.length} test{data.results.length === 1 ? "" : "s"}
            </span>
          </div>
          <div className="mt-4">
            <ScoreTrendChart results={data.results} />
          </div>
        </section>

        {/* Topic mastery */}
        <section className="rounded-2xl border border-white/40 bg-white/60 backdrop-blur-md p-6 shadow-lg transition-all hover:shadow-xl">
          <div className="flex items-center gap-3">
            <div className="inline-flex rounded-xl bg-gradient-to-br from-emerald-500 to-green-600 p-2.5 text-white shadow-sm">
               <BookOpen className="h-5 w-5" />
            </div>
            <div>
              <h2 className="text-lg font-semibold text-slate-900">Topic mastery</h2>
              <p className="text-xs text-slate-500">Updated after every test. Shows your most recent score per topic.</p>
            </div>
          </div>
          <div className="mt-4">
            <MasteryHeatmap entries={data.mastery} />
          </div>
        </section>

        {/* School membership */}
        <SchoolCard
          school={data.subscription.school ?? null}
          onSchoolPilot={data.subscription.onSchoolPilot ?? false}
          onJoined={() => window.location.reload()}
        />

        {/* Billing / Purchases History */}
        <div id="purchases" className="scroll-mt-24">
          <BillingHistoryCard onPurchaseMore={() => setShowUpgrade(true)} />
        </div>

        {/* Recent papers */}
        <section className="rounded-2xl border border-white/40 bg-white/60 backdrop-blur-md p-6 shadow-lg transition-all hover:shadow-xl">
          <div className="flex items-center gap-3">
            <div className="inline-flex rounded-xl bg-gradient-to-br from-blue-500 to-cyan-500 p-2.5 text-white shadow-sm">
              <FileText className="h-5 w-5" />
            </div>
            <h2 className="text-lg font-semibold text-slate-900">Recent papers</h2>
          </div>
          <div className="mt-3">
            <RecentPapersCard papers={data.papers} />
          </div>
        </section>

        {/* Leaderboard */}
        <LeaderboardSection />

      </div>

      <UpgradeModal
        open={showUpgrade}
        onClose={() => setShowUpgrade(false)}
        onUpgraded={() => {
          setShowUpgrade(false);
          window.location.reload();
        }}
      />
    </>
  );
}

function WeeklyReport({ results }: { results: DashboardSummary["results"] }) {
  const weekAgo = new Date(Date.now() - 7 * 86_400_000).toISOString();
  const prevWeekAgo = new Date(Date.now() - 14 * 86_400_000).toISOString();

  const thisWeek = results.filter((r) => r.completedAt >= weekAgo);
  const lastWeek = results.filter((r) => r.completedAt >= prevWeekAgo && r.completedAt < weekAgo);

  if (thisWeek.length === 0 && lastWeek.length === 0) return null;

  const avgScore = (arr: typeof results) =>
    arr.length === 0
      ? null
      : Math.round(arr.reduce((a, r) => a + (r.totalQuestions > 0 ? (r.score / r.totalQuestions) * 100 : 0), 0) / arr.length);

  const thisAvg = avgScore(thisWeek);
  const lastAvg = avgScore(lastWeek);
  const delta = thisAvg !== null && lastAvg !== null ? thisAvg - lastAvg : null;

  const subjectSet = new Set(thisWeek.map((r) => r.subject));
  const subjects = [...subjectSet];

  const motivation =
    thisWeek.length === 0
      ? "No practice yet this week. Even 5 minutes counts!"
      : delta !== null && delta > 5
      ? `Up ${delta}% vs last week — you're improving! 🚀`
      : delta !== null && delta < -5
      ? "Scores dipped a bit — review your weak topics below."
      : thisWeek.length >= 5
      ? "Fantastic consistency this week! Keep it going."
      : "Good start — aim for 5 sessions this week.";

  return (
    <section className="overflow-hidden rounded-2xl border border-slate-200 bg-gradient-to-br from-white to-slate-50 shadow-sm">
      <div className="flex items-center gap-3 border-b border-slate-100 px-6 py-4">
        <div className="inline-flex rounded-xl bg-gradient-to-br from-violet-500 to-purple-600 p-2 text-white shadow-sm">
          <BarChart2 className="h-4 w-4" />
        </div>
        <h2 className="text-lg font-semibold text-slate-900">This Week</h2>
        <span className="ml-auto text-xs text-slate-400">Last 7 days</span>
      </div>
      <div className="p-6">
        <div className="grid gap-4 sm:grid-cols-3">
          <div className="rounded-xl bg-brand-50 p-4 text-center">
            <p className="text-2xl font-extrabold text-brand-700">{thisWeek.length}</p>
            <p className="mt-0.5 text-xs text-brand-600">Tests this week</p>
          </div>
          <div className="rounded-xl bg-emerald-50 p-4 text-center">
            <p className="text-2xl font-extrabold text-emerald-700">
              {thisAvg !== null ? `${thisAvg}%` : "—"}
            </p>
            <p className="mt-0.5 text-xs text-emerald-600">Average score</p>
          </div>
          <div className="rounded-xl bg-violet-50 p-4 text-center">
            <p className="text-2xl font-extrabold text-violet-700">{subjects.length}</p>
            <p className="mt-0.5 text-xs text-violet-600">
              {subjects.length === 1 ? "Subject" : "Subjects"} practiced
            </p>
          </div>
        </div>

        {delta !== null && (
          <div className={`mt-4 flex items-center gap-2 rounded-lg px-3 py-2 text-sm ${delta >= 0 ? "bg-emerald-50 text-emerald-700" : "bg-red-50 text-red-700"}`}>
            <TrendingUp className={`h-4 w-4 ${delta >= 0 ? "" : "rotate-180"}`} />
            <span className="font-medium">
              {delta >= 0 ? `+${delta}%` : `${delta}%`} vs last week
            </span>
          </div>
        )}

        {subjects.length > 0 && (
          <div className="mt-4 flex flex-wrap gap-1.5">
            {subjects.map((s) => (
              <span key={s} className="rounded-full bg-slate-100 px-3 py-1 text-xs font-medium text-slate-600">
                {s}
              </span>
            ))}
          </div>
        )}

        <p className="mt-4 text-xs italic text-slate-500">{motivation}</p>
      </div>
    </section>
  );
}

function SchoolCard({
  school,
  onSchoolPilot,
  onJoined,
}: {
  school: { name: string; logoUrl?: string; pilotEndsAt?: string } | null;
  onSchoolPilot: boolean;
  onJoined: () => void;
}) {
  const { getToken } = useAuth();
  const [code, setCode] = useState("");
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [success, setSuccess] = useState(false);

  if (onSchoolPilot && school) {
    const daysLeft = school.pilotEndsAt
      ? Math.max(0, Math.ceil((new Date(school.pilotEndsAt).getTime() - Date.now()) / 86_400_000))
      : null;
    return (
      <section className="rounded-2xl border border-emerald-200 bg-emerald-50 p-6 shadow-sm">
        <div className="flex items-center gap-3 mb-4">
          <div className="inline-flex rounded-xl bg-gradient-to-br from-emerald-500 to-green-600 p-2.5 text-white shadow-sm">
            <SchoolIcon className="h-5 w-5" />
          </div>
          <div>
            <h2 className="text-lg font-semibold text-slate-900">School Pilot</h2>
            <p className="text-xs text-emerald-700">Full access provided by your school</p>
          </div>
        </div>
        <div className="flex items-center gap-4 rounded-xl border border-emerald-200 bg-white p-4">
          {school.logoUrl ? (
            // eslint-disable-next-line @next/next/no-img-element
            <img src={school.logoUrl} alt={school.name} className="h-12 w-12 rounded-lg object-contain border border-slate-200" />
          ) : (
            <div className="flex h-12 w-12 items-center justify-center rounded-lg bg-emerald-100 text-emerald-700 text-xl font-bold">
              {school.name.charAt(0)}
            </div>
          )}
          <div className="flex-1">
            <p className="font-bold text-slate-900">{school.name}</p>
            {daysLeft !== null && (
              <p className="text-xs text-slate-500 mt-0.5">
                {daysLeft > 0 ? `Pilot access expires in ${daysLeft} day${daysLeft === 1 ? "" : "s"}` : "Pilot period has ended"}
              </p>
            )}
          </div>
          <div className="flex items-center gap-1.5 rounded-full bg-emerald-100 px-3 py-1 text-xs font-semibold text-emerald-700">
            <CheckCircle2 className="h-3.5 w-3.5" /> Active
          </div>
        </div>
      </section>
    );
  }

  async function handleJoin(e: React.FormEvent) {
    e.preventDefault();
    if (!code.trim()) return;
    setLoading(true);
    setError(null);
    try {
      const token = await getToken();
      const res = await fetch(`${API_URL}/api/schools/join`, {
        method: "POST",
        headers: { "Content-Type": "application/json", Authorization: `Bearer ${token}` },
        body: JSON.stringify({ inviteCode: code.trim().toUpperCase() }),
      });
      if (res.ok) {
        const data = await res.json();
        localStorage.setItem("schoolInfo", JSON.stringify({ name: data.name, logoUrl: data.logoUrl }));
        setSuccess(true);
        setTimeout(onJoined, 1200);
      } else {
        const err = await res.json().catch(() => ({}));
        setError(err.message ?? "Invalid or expired invite code.");
      }
    } catch {
      setError("Could not connect. Please try again.");
    } finally {
      setLoading(false);
    }
  }

  return (
    <section className="rounded-2xl border border-slate-200 bg-white p-6 shadow-sm">
      <div className="flex items-center gap-3 mb-4">
        <div className="inline-flex rounded-xl bg-gradient-to-br from-violet-500 to-indigo-600 p-2.5 text-white shadow-sm">
          <SchoolIcon className="h-5 w-5" />
        </div>
        <div>
          <h2 className="text-lg font-semibold text-slate-900">School Access</h2>
          <p className="text-xs text-slate-500">Enter your school&apos;s invite code for free full access</p>
        </div>
      </div>
      {success ? (
        <div className="flex items-center gap-2 rounded-xl border border-emerald-200 bg-emerald-50 p-4 text-sm font-medium text-emerald-700">
          <CheckCircle2 className="h-4 w-4" /> Joined! Refreshing your access…
        </div>
      ) : (
        <form onSubmit={handleJoin} className="flex gap-2">
          <input
            type="text"
            value={code}
            onChange={(e) => { setCode(e.target.value.toUpperCase()); setError(null); }}
            placeholder="e.g. DELA2526"
            maxLength={12}
            className="flex-1 rounded-xl border border-slate-300 bg-slate-50 px-4 py-2.5 text-sm font-mono tracking-widest focus:border-brand-500 focus:outline-none focus:ring-1 focus:ring-brand-500"
          />
          <button
            type="submit"
            disabled={loading || !code.trim()}
            className="inline-flex items-center gap-1.5 rounded-xl bg-brand-600 px-5 py-2.5 text-sm font-semibold text-white transition hover:bg-brand-700 disabled:opacity-50"
          >
            {loading ? <Loader2 className="h-4 w-4 animate-spin" /> : "Join"}
          </button>
        </form>
      )}
      {error && <p className="mt-2 text-xs font-medium text-red-600">{error}</p>}
    </section>
  );
}

function Stat({
  label,
  value,
  sub,
  accent,
  gradient,
}: {
  label: string;
  value: string;
  sub?: string;
  accent?: string;
  gradient?: string;
}) {
  return (
    <div className="relative overflow-hidden rounded-2xl border border-white/40 bg-white/70 backdrop-blur-md p-5 shadow-md transition-all hover:scale-105 hover:shadow-lg">
      {gradient && (
        <div className={`absolute left-0 right-0 top-0 h-1 bg-gradient-to-r ${gradient}`} />
      )}
      <p className="text-xs uppercase tracking-wide text-slate-500">{label}</p>
      <p className={`mt-1 text-2xl font-bold ${accent ?? "text-slate-900"}`}>{value}</p>
      {sub && <p className="mt-1 text-xs text-slate-500">{sub}</p>}
    </div>
  );
}
