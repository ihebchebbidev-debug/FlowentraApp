import { useState } from "react";
import { ArrowRight, Package, MapPin } from "lucide-react";
import { Dialog, DialogContent, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Card, CardContent } from "@/components/ui/card";
import { Badge } from "@/components/ui/badge";
import { Textarea } from "@/components/ui/textarea";
import { useToast } from "@/hooks/use-toast";
import { useTranslation } from "react-i18next";
import { useQueryClient } from "@tanstack/react-query";
import { useLocations } from "@/modules/articles/hooks/useArticles";
import { articlesApi } from "@/services/api/articlesApi";

interface TransferModalProps {
  isOpen: boolean;
  onClose: () => void;
  article?: {
    id: string;
    name: string;
    sku: string;
    stock: number;
    location: string;
  };
}

export function TransferModal({ isOpen, onClose, article }: TransferModalProps) {
  const { toast } = useToast();
  const { t } = useTranslation('articles');
  const queryClient = useQueryClient();
  const { locations } = useLocations();
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [transferData, setTransferData] = useState({
    quantity: "",
    toLocation: "",
    reason: "",
    notes: ""
  });

  const handleInputChange = (field: string, value: string) => {
    setTransferData(prev => ({ ...prev, [field]: value }));
  };

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!article || isSubmitting) return;

    setIsSubmitting(true);
    try {
      // Relocate the article to the selected destination location.
      // The stock model tracks a single location per article, so a transfer
      // moves the article's location rather than splitting stock quantities.
      await articlesApi.update(article.id, { locationId: Number(transferData.toLocation) } as any);

      const destination = locations.find((l) => String(l.id) === transferData.toLocation);

      await queryClient.invalidateQueries({ queryKey: ['articles'] });
      await queryClient.invalidateQueries({ queryKey: ['article', article.id] });

      toast({
        title: t('transfer.success'),
        description: t('transfer.success_message', { quantity: destination?.name ?? '', name: article.name }),
      });

      // Reset form and close modal
      setTransferData({
        quantity: "",
        toLocation: "",
        reason: "",
        notes: ""
      });
      onClose();
    } catch (error) {
      const _err = error as any;
      toast({
        title: t('transfer.error'),
        description: _err?.message || t('transfer.error_message'),
        variant: "destructive",
      });
    } finally {
      setIsSubmitting(false);
    }
  };

  const isFormValid = Boolean(transferData.quantity && transferData.toLocation && transferData.reason);

  return (
    <Dialog open={isOpen} onOpenChange={onClose}>
      <DialogContent className="max-w-2xl">
        <DialogHeader>
          <DialogTitle className="flex items-center gap-2">
            <Package className="h-5 w-5" />
            {t('transfer.title')}
          </DialogTitle>
        </DialogHeader>

        {article && (
          <Card className="bg-muted/50 border-dashed">
            <CardContent className="p-4">
              <div className="flex items-center justify-between">
                <div>
                  <h3 className="font-semibold text-foreground">{article.name}</h3>
                  <p className="text-sm text-muted-foreground">SKU: {article.sku}</p>
                </div>
                <div className="text-right">
                  <Badge className="status-info">
                    <MapPin className="h-3 w-3 mr-1" />
                    {article.location}
                  </Badge>
                  <p className="text-sm text-muted-foreground mt-1">
                    {t('transfer.available_units', { count: article.stock })}
                  </p>
                </div>
              </div>
            </CardContent>
          </Card>
        )}

        <form onSubmit={handleSubmit} className="space-y-6">
          <div className="grid grid-cols-1 md:grid-cols-2 gap-4">
            <div className="space-y-2">
              <Label htmlFor="quantity">{t('transfer.quantity_label')} *</Label>
              <Input
                id="quantity"
                type="number"
                value={transferData.quantity}
                onChange={(e) => handleInputChange("quantity", e.target.value)}
                placeholder={t('detail.enter_quantity')}
                min="1"
                max={article?.stock}
                required
              />
            </div>
            <div className="space-y-2">
              <Label htmlFor="reason">{t('transfer.reason_label')} *</Label>
              <Select value={transferData.reason} onValueChange={(value) => handleInputChange("reason", value)}>
                <SelectTrigger>
                  <SelectValue placeholder={t('transfer.select_reason')} />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="field_service">{t('transfer.reasons.field_service')}</SelectItem>
                  <SelectItem value="maintenance">{t('transfer.reasons.maintenance')}</SelectItem>
                  <SelectItem value="restocking">{t('transfer.reasons.restocking')}</SelectItem>
                  <SelectItem value="emergency">{t('transfer.reasons.emergency')}</SelectItem>
                  <SelectItem value="project">{t('transfer.reasons.project')}</SelectItem>
                  <SelectItem value="other">{t('transfer.reasons.other')}</SelectItem>
                </SelectContent>
              </Select>
            </div>
          </div>

          <div className="space-y-4">
            <Label>{t('transfer.destination')}</Label>
            
            {/* Location Option */}
            <div className="space-y-2">
              <Label htmlFor="toLocation" className="text-sm font-normal">{t('transfer.to_location')}</Label>
              <Select value={transferData.toLocation} onValueChange={(value) => handleInputChange("toLocation", value)}>
                <SelectTrigger>
                  <SelectValue placeholder={t('transfer.select_location')} />
                </SelectTrigger>
                <SelectContent>
                  {locations.map((location) => (
                    <SelectItem key={location.id} value={String(location.id)}>
                      {location.name}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            </div>
          </div>

          <div className="space-y-2">
            <Label htmlFor="notes">{t('transfer.notes')}</Label>
            <Textarea
              id="notes"
              value={transferData.notes}
              onChange={(e) => handleInputChange("notes", e.target.value)}
              placeholder={t('transfer.notes_placeholder')}
              rows={3}
            />
          </div>

          <div className="flex justify-end gap-3">
            <Button type="button" variant="outline" onClick={onClose}>
              {t('transfer.cancel')}
            </Button>
            <Button type="submit" disabled={!isFormValid || isSubmitting} className="gradient-primary text-white">
              <ArrowRight className="h-4 w-4 mr-2" />
              {t('transfer.complete')}
            </Button>
          </div>
        </form>
      </DialogContent>
    </Dialog>
  );
}