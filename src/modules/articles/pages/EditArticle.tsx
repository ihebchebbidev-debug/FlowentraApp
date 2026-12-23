import { useState } from "react";
import { ArrowLeft, Loader2 } from "lucide-react";
import { Link, useNavigate, useParams } from "react-router-dom";
import { useTranslation } from "react-i18next";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Button } from "@/components/ui/button";
import { useToast } from "@/hooks/use-toast";
import { ArticleForm } from "../components/ArticleForm";
import { articlesApi } from "@/services/api/articlesApi";
import type { CreateArticleRequest } from "@/types/articles";

// Real article edit page. Previously this was a mock stub that only console.logged
// the form and showed a success toast, so every edit was silently lost. It now
// loads the article and persists through the same ArticleForm + articlesApi.update
// path the ArticleDetail edit modal uses.
const EditArticle = () => {
  const navigate = useNavigate();
  const { toast } = useToast();
  const { t } = useTranslation("articles");
  const { id } = useParams();
  const queryClient = useQueryClient();
  const [isUpdating, setIsUpdating] = useState(false);

  const { data: article, isLoading, error } = useQuery({
    queryKey: ["article", id],
    queryFn: async () => {
      if (!id) throw new Error("No article ID");
      return articlesApi.getById(id);
    },
    enabled: !!id,
    retry: 2,
    staleTime: 0,
    gcTime: 0,
    refetchOnMount: "always",
  });

  const handleSubmit = async (data: CreateArticleRequest) => {
    if (!id) return;
    setIsUpdating(true);
    try {
      await articlesApi.update(id, data);
      toast({
        title: t("messages.update_success", "Article updated"),
        description: t("messages.article_updated", "The article has been updated successfully."),
      });
      queryClient.invalidateQueries({ queryKey: ["article", id] });
      queryClient.invalidateQueries({ queryKey: ["articles"] });
      navigate(`/dashboard/articles/${id}`);
    } catch (err) {
      console.error("Failed to update article:", err);
      toast({
        title: t("messages.error", "Error"),
        description: t("messages.update_failed", "Failed to update article."),
        variant: "destructive",
      });
    } finally {
      setIsUpdating(false);
    }
  };

  if (isLoading) {
    return (
      <div className="p-4 sm:p-6 space-y-6 animate-pulse">
        <div className="h-7 w-48 bg-muted rounded" />
        <div className="h-64 w-full bg-muted/40 rounded-lg" />
      </div>
    );
  }

  if (error || !article) {
    return (
      <div className="h-[60vh] flex flex-col items-center justify-center gap-4">
        <p className="text-muted-foreground">{t("detail.not_found", "Article not found")}</p>
        <Button asChild>
          <Link to="/dashboard/articles">{t("detail.back", "Back to Articles")}</Link>
        </Button>
      </div>
    );
  }

  return (
    <div className="space-y-6 p-4 sm:p-6">
      <div className="flex items-center gap-4">
        <Button variant="ghost" size="sm" asChild>
          <Link to={`/dashboard/articles/${id}`}>
            <ArrowLeft className="h-4 w-4 mr-2" />
            {t("detail.back", "Back")}
          </Link>
        </Button>
        <div>
          <h1 className="text-2xl sm:text-3xl lg:text-4xl font-bold text-foreground">
            {t("edit.title", "Edit Article")}
          </h1>
          <p className="text-muted-foreground">{t("edit.subtitle", "Update item information")}</p>
        </div>
      </div>

      <ArticleForm
        article={article}
        onSubmit={handleSubmit}
        onCancel={() => navigate(`/dashboard/articles/${id}`)}
        isSubmitting={isUpdating}
      />

      {isUpdating && (
        <div className="flex items-center gap-2 text-sm text-muted-foreground">
          <Loader2 className="h-4 w-4 animate-spin" /> {t("messages.saving", "Saving…")}
        </div>
      )}
    </div>
  );
};

export default EditArticle;
