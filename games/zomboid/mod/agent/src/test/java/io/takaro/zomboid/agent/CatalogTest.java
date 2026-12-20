package io.takaro.zomboid.agent;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import io.takaro.zomboid.core.model.GameItem;
import io.takaro.zomboid.core.model.InventoryItem;

import java.util.ArrayList;
import java.util.List;

import org.junit.jupiter.api.Test;

class CatalogTest {

    @Test
    void buildItemsMapsFieldsAndFallsBackToAReadableName() {
        List<Catalog.ItemRow> rows = List.of(
                new Catalog.ItemRow("Base.Axe", "Axe", "Weapon"),
                new Catalog.ItemRow("Base.Nails", "", "Material"));
        List<GameItem> items = Catalog.buildItems(rows, icon -> null);

        assertEquals(2, items.size());
        assertEquals("Base.Axe", items.get(0).code());
        assertEquals("Axe", items.get(0).name());
        assertEquals("Weapon", items.get(0).description());
        assertEquals("Nails", items.get(1).name());
    }

    @Test
    void itemNamePrefersTheTranslationThenTheScriptName() {
        java.util.Map<String, String> mods = java.util.Map.of(
                "Mod.CraftMag1", "Survivor's Craft Digest", "Base.Axe", "Renamed Axe");
        // The game reports the code as the name of an item without one.
        assertEquals("Survivor's Craft Digest", Catalog.itemName("Mod.CraftMag1", "Mod.CraftMag1", mods));
        assertEquals("Renamed Axe", Catalog.itemName("Base.Axe", "Axe", mods));
        assertEquals("Hammer", Catalog.itemName("Base.Hammer", "Hammer", mods));
    }

    @Test
    void hiddenBodyOverlaysAreNotItems() {
        List<InventoryItem> inventory = Catalog.groupInventory(List.of(
                new Catalog.InvRow("Base.Wound_Neck_Laceration_Male", "Base.Wound_Neck_Laceration_Male", 10, 10, true),
                new Catalog.InvRow("Base.Bandage_Neck", "Base.Bandage_Neck", 10, 10, true),
                new Catalog.InvRow("Base.Bandage", "Bandage", 0, 0)));
        assertEquals(List.of("Base.Bandage"), inventory.stream().map(InventoryItem::code).toList());

        List<GameItem> items = Catalog.buildItems(List.of(
                new Catalog.ItemRow("Base.Wound_Neck_Laceration_Male", "Base.Wound_Neck_Laceration_Male", "Wound", null, true),
                new Catalog.ItemRow("Base.Bandage", "Bandage", "FirstAid")), icon -> null);
        assertEquals(List.of("Base.Bandage"), items.stream().map(GameItem::code).toList());
    }

    @Test
    void itemWithoutAnyNameGetsAReadableOne() {
        assertEquals("Survivor Craft Mag 1", Catalog.nameFromCode("Mod.SurvivorCraftMag1"));
        assertEquals("Fruit Salad Clay", Catalog.nameFromCode("Base.FruitSaladClay"));
        assertEquals("AK 47 Magazine", Catalog.nameFromCode("Mod.AK_47_Magazine"));
        assertEquals("USB Stick", Catalog.nameFromCode("Mod.USBStick"));
        assertEquals("Mod._", Catalog.nameFromCode("Mod._"));
        assertEquals("Survivor Craft Mag 1", Catalog.groupInventory(List.of(
                new Catalog.InvRow("Mod.SurvivorCraftMag1", "Mod.SurvivorCraftMag1", 0, 0))).get(0).name());
    }

    @Test
    void buildItemsDeduplicatesByCodeAndSkipsBlankCodes() {
        List<Catalog.ItemRow> rows = new ArrayList<>();
        rows.add(new Catalog.ItemRow("Base.Axe", "Axe", "Weapon"));
        rows.add(new Catalog.ItemRow("Base.Axe", "Axe (dupe)", "Weapon")); // dupe -> dropped
        rows.add(new Catalog.ItemRow("", "No code", "X"));                  // blank -> dropped
        rows.add(null);                                                     // null -> dropped
        rows.add(new Catalog.ItemRow("Base.Hammer", "Hammer", "Tool"));

        List<GameItem> items = Catalog.buildItems(rows, icon -> null);
        assertEquals(2, items.size());
        assertEquals("Base.Axe", items.get(0).code());
        assertEquals("Axe", items.get(0).name()); // first occurrence wins
        assertEquals("Base.Hammer", items.get(1).code());
    }

    @Test
    void buildItemsHandlesNullList() {
        assertTrue(Catalog.buildItems(null, icon -> null).isEmpty());
    }

    @Test
    void groupInventoryCountsEntriesByFullType() {
        List<Catalog.InvRow> rows = List.of(
                new Catalog.InvRow("Base.Nails", "Nails", 0, 0),
                new Catalog.InvRow("Base.Nails", "Nails", 0, 0),
                new Catalog.InvRow("Base.Axe", "Axe", 8, 10));
        List<InventoryItem> grouped = Catalog.groupInventory(rows);

        assertEquals(2, grouped.size());
        InventoryItem nails = grouped.get(0);
        assertEquals("Base.Nails", nails.code());
        assertEquals(2, nails.amount()); // two entries, whatever the script's bundle size
        assertEquals("", nails.quality()); // no condition track

        InventoryItem axe = grouped.get(1);
        assertEquals("Base.Axe", axe.code());
        assertEquals(1, axe.amount());
        assertEquals("8/10", axe.quality());
    }

    @Test
    void groupInventoryCountsFiveGivenNailsAsFive() {
        List<Catalog.InvRow> rows = new java.util.ArrayList<>();
        for (int i = 0; i < 5; i++) {
            rows.add(new Catalog.InvRow("Base.Nails", "Nails", 0, 0));
        }
        assertEquals(5, Catalog.groupInventory(rows).get(0).amount());
    }

    @Test
    void formatQuality() {
        assertEquals("8/10", Catalog.formatQuality(8, 10));
        assertEquals("", Catalog.formatQuality(5, 0));
        assertEquals("", Catalog.formatQuality(0, -1));
    }

    private static final java.util.Map<String, String> VEHICLE_TEXT = java.util.Map.of(
            "IGUI_VehicleNamePickUpVan", "Dash Bulldriver",
            "IGUI_VehicleNameSportsCar", "Chevalier Cossette",
            "IGUI_VehicleNameBurntCar", "Burnt %1",
            "IGUI_VehicleNameModernCar", "Dash Elite");

    private static String vehicleText(String key, String arg) {
        String text = VEHICLE_TEXT.get(key);
        return text == null || arg == null ? text : text.replace("%1", arg);
    }

    @Test
    void vehicleDisplayNamePrefersCarModelTranslation() {
        assertEquals("Dash Bulldriver",
                Catalog.vehicleDisplayName("PickUpVan_Camo", "PickUpVan", CatalogTest::vehicleText));
        assertEquals("Chevalier Cossette",
                Catalog.vehicleDisplayName("SportsCar", null, CatalogTest::vehicleText));
    }

    @Test
    void vehicleDisplayNameWrapsBurntVariants() {
        assertEquals("Burnt Chevalier Cossette",
                Catalog.vehicleDisplayName("SportsCarBurnt", null, CatalogTest::vehicleText));
    }

    @Test
    void vehicleDisplayNameFallsBackToScriptName() {
        assertEquals("MysteryVan",
                Catalog.vehicleDisplayName("MysteryVan", "", CatalogTest::vehicleText));
    }

    @Test
    void vehicleDisplayNameUsesBaseModelForUntranslatedVariants() {
        assertEquals("Wrecked Dash Elite",
                Catalog.vehicleDisplayName("ModernCarSmashedLeft", null, CatalogTest::vehicleText));
        assertEquals("Dash Elite",
                Catalog.vehicleDisplayName("ModernCar_Martin", null, CatalogTest::vehicleText));
        assertEquals("Chevalier Cossette",
                Catalog.vehicleDisplayName("SportsCar_ez", null, CatalogTest::vehicleText));
    }
}
