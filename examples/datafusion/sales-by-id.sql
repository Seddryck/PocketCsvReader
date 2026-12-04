SELECT customer_id, CAST(amount AS DECIMAL(12, 2)) AS amount
FROM sales
WHERE region = 'west' AND customer_id = 1;
